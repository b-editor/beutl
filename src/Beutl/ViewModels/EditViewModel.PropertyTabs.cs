using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.ProjectSystem;
using Beutl.ViewModels.Dock;

namespace Beutl.ViewModels;

public partial class EditViewModel
{
    // While set, a property tab shows the selection without coming to the front, whether it was open or is
    // added, so a layout being restored or applied keeps the tabs it put in front.
    private bool _keepFrontTabs;

    // While set, the selection adds no property tab, so one that is closed stays closed.
    private bool _keepClosedTabs;

    // A layout change replaces the property tabs with empty ones, which show the selection only once it is
    // opened in them again.
    internal void OpenSelectionInPropertyTabs()
    {
        KeepingFrontTabs(() => OpenSelectionInPropertyTabs(_editorSelection.SelectedObject.Value));
    }

    // Selects an element the user did not pick, such as one an agent edited, without covering the tool the user
    // looks at: the element property tab comes forward only over another one, and otherwise stays behind or closed.
    // Returns the tab that shows the element in front, if any.
    internal ElementPropertyTabViewModel? SelectWithoutCoveringTools(Element element)
    {
        // The tab that takes the element, or the one a new tab for it opens beside.
        ElementPropertyTabViewModel? open = ElementPropertyTabViewModel.FindReusable(this, element)
                                            ?? FindToolTab<ElementPropertyTabViewModel>();
        bool propertiesInFront = open != null && DockHost.FindFrontTool(open) is ElementPropertyTabViewModel;
        KeepingFrontTabs(() => _editorSelection.Select(element, notifyIfSelected: true), keepClosedTabs: !propertiesInFront);
        if (!propertiesInFront || FindToolTab<ElementPropertyTabViewModel>(tab => tab.Element.Value == element) is not { } shown)
            return null;

        OpenToolTab(shown);
        return shown;
    }

    private void KeepingFrontTabs(Action action, bool keepClosedTabs = false)
    {
        _keepFrontTabs = true;
        _keepClosedTabs = keepClosedTabs;
        try
        {
            action();
        }
        finally
        {
            _keepFrontTabs = false;
            _keepClosedTabs = false;
        }
    }

    // The property tabs show what they are opened with, as other tools do; selecting opens the selection in them.
    private void OpenSelectionInPropertyTabs(CoreObject? selected)
    {
        // The property tab follows the selection only while one is open; property editors open it.
        if (selected != null && FindToolTab<ObjectPropertyTabViewModel>() != null)
        {
            OpenInPropertyTab(
                ObjectPropertyTabViewModel.FindReusable(this, selected),
                () => new ObjectPropertyTabViewModel(this),
                tab => tab.NavigateCore(selected, false, null));
        }

        // The tool pickers leave the element property tab out, so selecting opens it even after it was closed.
        // It comes last, so it ends in front where both tools share a dock.
        if (selected is Element element)
        {
            OpenInPropertyTab(
                ElementPropertyTabViewModel.FindReusable(this, element),
                () => new ElementPropertyTabViewModel(this),
                tab => tab.Element.Value = element);
        }
        else if (selected is null)
        {
            // Without a selection they show the settings of the scene. A pinned one keeps its element.
            foreach (BeutlToolDockable tool in DockHost.Factory.EnumerateTools())
            {
                if (tool.ToolContext is ElementPropertyTabViewModel { IsPinned.Value: false } properties)
                    properties.Element.Value = null;
            }
        }
    }

    private void OpenInPropertyTab<T>(T? reusable, Func<T> create, Action<T> show)
        where T : class, IToolContext
    {
        if (reusable == null && _keepClosedTabs)
            return;

        T tab = reusable ?? create();
        show(tab);

        bool activate = !_keepFrontTabs && (reusable == null || !DockHost.IsAutoHidden(reusable));
        if (!DockHost.OpenToolTab(tab, target: null, activate) && reusable == null)
        {
            tab.Dispose();
        }
    }
}

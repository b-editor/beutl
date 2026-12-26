using Avalonia.Threading;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;

namespace Beutl.AgentHost;

// The editor a live call that names no scene works in. A call of an Agent tab thread's turn works in the thread's own editor,
// whose project may be kept in the background, or else in another open editor of that project. It never falls back to the
// tab the user selected, which can be of another project. Any other call, such as an external client's, works in that tab.
internal static class AgentRequestEditor
{
    // turn is AgentTurnHistoryTracker.RequestTurn, read before the call moved to the UI thread, where this runs.
    internal static EditViewModel? Resolve(EditorService editors, AgentTurnHistoryTracker.Turn? turn)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (turn is null)
            return editors.SelectedTabItem.Value?.Context.Value as EditViewModel;

        if (turn.Editor is EditViewModel { IsDisposingOrDisposed: false } own && IsOpen(editors, own))
            return own;

        return turn.ProjectFile is { } file && editors.Sessions.Find(file)?.Project is { } project
            ? EditorsOf(editors, project).FirstOrDefault()
            : null;
    }

    // The open scene editors of a loaded project: its tabs while the window shows it, or else those put aside for it.
    internal static IEnumerable<EditViewModel> EditorsOf(EditorService editors, Project project)
    {
        IEnumerable<EditorTabItem> items =
            ReferenceEquals(editors.Sessions.ActiveSession.Value?.Project, project) ? editors.TabItems
            : editors.TryGetInactiveTabs(project, out EditorService.InactiveTabSet? aside) ? aside.Items
            : [];
        return items
            .Select(item => item.Context.Value)
            .OfType<EditViewModel>()
            .Where(editor => !editor.IsDisposingOrDisposed);
    }

    private static bool IsOpen(EditorService editors, EditViewModel editor) =>
        editor.Scene.FindHierarchicalParent<Project>() is { } project
            ? editors.Sessions.Find(project) is not null
            : IsShown(editors, editor);

    // Whether the editor is among the tabs the window shows, rather than put aside with a project in the background.
    internal static bool IsShown(EditorService editors, EditViewModel editor) =>
        editors.TabItems.Any(item => ReferenceEquals(item.Context.Value, editor));
}

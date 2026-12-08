using Avalonia.Threading;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Services;

// Swaps an extension's objects in every scene loaded in any window, for fallbacks and back, while the projects stay open
// (b-editor/beutl#5384). A selected object stays selected through its replacement. Each scene editor that held a swapped
// object, or a reference to one, loses its undo history, whose operations hold the old objects and would keep the
// extension loaded; the operation that reloads the extension tells the user.
internal static class LoadedSceneObjectSwap
{
    // Call it once TypeUnloadNotifier announced the extension's types.
    public static Task<LoadedSceneSwapResult> TakeOutAsync(EditorService editors, Func<Type, bool> belongsToExtension)
        => SwapAsync(editors, scenes => ExtensionObjectSwap.TakeOut(scenes, belongsToExtension));

    // Call it once a build of the extension is loaded.
    public static Task<LoadedSceneSwapResult> PutBackAsync(EditorService editors, Func<Type, bool> belongsToExtension)
        => SwapAsync(editors, scenes => ExtensionObjectSwap.PutBack(scenes, belongsToExtension));

    private static async Task<LoadedSceneSwapResult> SwapAsync(
        EditorService editors, Func<IEnumerable<object>, ObjectSwapResult> swap)
    {
        ArgumentNullException.ThrowIfNull(editors);
        Dispatcher.UIThread.VerifyAccess();
        EditorTabItem[] tabs;
        // A history cannot be cleared while a gesture edits it, so the swap waits for every gesture to end. It runs
        // without awaiting from here on, so no new one starts in between.
        while (true)
        {
            tabs = [.. editors.EditorsOfEveryWindow
                .SelectMany(service => service.Workspaces)
                .SelectMany(workspace => workspace.TabItems)
                .Distinct()];
            if (!tabs.Any(tab => tab.Context.Value is EditViewModel
                { IsDisposingOrDisposed: false, HistoryManager.IsEditing: true }))
            {
                break;
            }

            await EditorService.WaitForEditSessionsAsync(tabs);
        }

        EditViewModel[] sceneEditors =
        [
            .. tabs.Select(tab => tab.Context.Value)
                .OfType<EditViewModel>()
                .Where(editor => !editor.IsDisposingOrDisposed)
                .Distinct()
        ];
        Scene[] scenes =
        [
            .. editors.Sessions.Ledger.Sessions
                .SelectMany(session => session.Project.Items.OfType<Scene>())
                .Concat(sceneEditors.Select(editor => editor.Scene))
                .Distinct()
        ];

        // The user's last edit stays an operation of its own rather than taking in the swap.
        foreach (EditViewModel editor in sceneEditors) editor.HistoryManager.Commit();
        // Read before the swap, as an editor drops a selected object once it leaves the scene.
        CoreObject?[] selected = [.. sceneEditors.Select(editor => Selection(editor).SelectedObject.Value)];
        // One project, or one scene outside a project, at a time: two copies share Ids, and a reference must not move to
        // the other copy.
        ObjectSwapResult[] results =
        [
            .. scenes.GroupBy(
                    scene => (object?)scene.FindHierarchicalParent<Project>() ?? scene, ReferenceEqualityComparer.Instance)
                .Select(project => swap(project))
        ];
        var result = new ObjectSwapResult(
            [.. results.SelectMany(part => part.Swapped)],
            [.. results.SelectMany(part => part.Left)],
            [.. results.SelectMany(part => part.ChangedRoots)]);
        if (result.ChangedRoots.Count == 0) return new LoadedSceneSwapResult(result, []);

        var replacements = result.Swapped.ToDictionary(
            swapped => (object)swapped.Old, swapped => swapped.New, ReferenceEqualityComparer.Instance);
        var changedScenes = result.ChangedRoots.ToHashSet(ReferenceEqualityComparer.Instance);
        var swappedIds = CollectSwappedIds(result.Swapped);
        var changedProjects = changedScenes
            .Select(root => (root as Scene)?.FindHierarchicalParent<Project>() ?? root)
            .ToHashSet(ReferenceEqualityComparer.Instance);
        InvalidateReferenceExpressionCaches(
            scenes.Where(scene => changedProjects.Contains((object?)scene.FindHierarchicalParent<Project>() ?? scene)),
            swappedIds);
        var cleared = new List<EditViewModel>();
        for (int i = 0; i < sceneEditors.Length; i++)
        {
            EditViewModel editor = sceneEditors[i];
            if (selected[i] is { } old && FindReplacement(result, replacements, old) is { } replacement)
                Selection(editor).Select(replacement);

            if (!changedScenes.Contains(editor.Scene)) continue;
            // The swap itself is a pending operation, which holds the old object until it is committed.
            editor.HistoryManager.Commit();
            editor.HistoryManager.Clear();
            cleared.Add(editor);
        }

        return new LoadedSceneSwapResult(result, cleared);
    }

    // The object that took the place of old: its replacement, or for an object inside a swapped one, the object with its
    // Id in the replacement.
    private static CoreObject? FindReplacement(
        ObjectSwapResult result, Dictionary<object, ICoreSerializable> replacements, CoreObject old)
    {
        if (replacements.TryGetValue(old, out ICoreSerializable? replacement)) return replacement as CoreObject;
        foreach (ObjectSwap swap in result.Swapped)
        {
            if (!ContainsObject(swap.Old, old)) continue;
            CoreObject? found = null;
            CoreSerializer.Visit(swap.New, visit =>
            {
                found = visit.Value is CoreObject created && created.Id.Value == old.Id.Value ? created : null;
                return found is not null;
            });
            return found;
        }

        return null;
    }

    private static bool ContainsObject(object root, object value)
        => CoreSerializer.Visit(root, visit => ReferenceEquals(visit.Value, value));

    private static HashSet<Guid> CollectSwappedIds(IReadOnlyList<ObjectSwap> swapped)
    {
        var ids = new HashSet<Guid>();
        foreach (ObjectSwap item in swapped)
        {
            CoreSerializer.Visit(item.Old, visit =>
            {
                if (visit.Value is CoreObject obj) ids.Add(obj.Id.Value);
                return false;
            });
        }
        return ids;
    }

    private static void InvalidateReferenceExpressionCaches(IEnumerable<Scene> scenes, HashSet<Guid> swappedIds)
    {
        if (swappedIds.Count == 0) return;
        foreach (Scene scene in scenes)
        {
            CoreSerializer.Visit(scene, visit =>
            {
                if (visit.Value is EngineObject engineObj)
                {
                    foreach (IProperty prop in engineObj.Properties)
                    {
                        if (prop is IExpressionProperty { Expression: IReferenceExpression reference and IReferenceExpressionCache cache }
                            && swappedIds.Contains(reference.ObjectId))
                        {
                            cache.InvalidateCache();
                        }
                    }
                }
                return false;
            });
        }
    }

    private static IEditorSelection Selection(EditViewModel editor) => editor.GetRequiredService<IEditorSelection>();
}

// HistoryCleared: the scene editors whose undo history the swap cleared.
internal sealed record LoadedSceneSwapResult(ObjectSwapResult Objects, IReadOnlyList<EditViewModel> HistoryCleared);

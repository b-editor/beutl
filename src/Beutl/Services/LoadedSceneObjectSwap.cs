using Avalonia.Threading;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Services;

// Swaps an extension's objects in every scene loaded in any window, for fallbacks and back, while the projects stay open
// (b-editor/beutl#5384). A selected object stays selected through its replacement. Each scene editor that held a swapped
// object, or a reference to one, loses its undo history, whose operations hold the old objects and would keep the
// extension loaded; so does one whose history holds an object of the extension no longer in the scene, such as an effect
// deleted from it (b-editor/beutl#5442). The operation that reloads the extension tells the user.
internal static class LoadedSceneObjectSwap
{
    // Call it once TypeUnloadNotifier announced the extension's types.
    public static Task<LoadedSceneSwapResult> TakeOutAsync(
        EditorService editors,
        Func<Type, bool> belongsToExtension
    ) => SwapAsync(editors, scenes => ExtensionObjectSwap.TakeOut(scenes, belongsToExtension), belongsToExtension);

    // Call it once a build of the extension is loaded.
    public static Task<LoadedSceneSwapResult> PutBackAsync(
        EditorService editors,
        Func<Type, bool> belongsToExtension
    ) => SwapAsync(editors, scenes => ExtensionObjectSwap.PutBack(scenes, belongsToExtension), heldBy: null);

    // The scene editors of the tabs that are not being closed, each once.
    internal static IEnumerable<EditViewModel> SceneEditors(IEnumerable<EditorTabItem> tabs) =>
        tabs.Select(tab => tab.Context.Value)
            .OfType<EditViewModel>()
            .Where(editor => !editor.IsDisposingOrDisposed)
            .Distinct();

    // heldBy: the extension whose objects a history must not keep, when they are taken out.
    private static async Task<LoadedSceneSwapResult> SwapAsync(
        EditorService editors,
        Func<IEnumerable<object>, ObjectSwapResult> swap,
        Func<Type, bool>? heldBy
    )
    {
        ArgumentNullException.ThrowIfNull(editors);
        Dispatcher.UIThread.VerifyAccess();
        EditorTabItem[] tabs;
        // A history cannot be cleared while a gesture edits it, so the swap waits for every gesture to end. It runs
        // without awaiting from here on, so no new one starts in between.
        while (true)
        {
            tabs = editors.TabItemsOfEveryWindow;
            if (
                !tabs.Any(tab =>
                    tab.Context.Value is EditViewModel { IsDisposingOrDisposed: false, HistoryManager.IsEditing: true }
                )
            )
            {
                break;
            }

            await EditorService.WaitForEditSessionsAsync(tabs);
        }

        EditViewModel[] sceneEditors = [.. SceneEditors(tabs)];
        Scene[] scenes =
        [
            .. editors
                .Sessions.Ledger.Sessions.SelectMany(session => session.Project.Items.OfType<Scene>())
                .Concat(sceneEditors.Select(editor => editor.Scene))
                .Distinct(),
        ];

        // The user's last edit stays an operation of its own rather than taking in the swap.
        foreach (EditViewModel editor in sceneEditors)
            editor.HistoryManager.Commit();
        // Read before the swap, as an editor drops a selected object once it leaves the scene.
        CoreObject?[] selected = [.. sceneEditors.Select(editor => Selection(editor).SelectedObject.Value)];
        // One project, or one scene outside a project, at a time: two copies share Ids, and a reference must not move to
        // the other copy.
        ObjectSwapResult[] results =
        [
            .. scenes
                .GroupBy(
                    scene => (object?)scene.FindHierarchicalParent<Project>() ?? scene,
                    ReferenceEqualityComparer.Instance
                )
                .Select(project => swap(project)),
        ];
        var result = new ObjectSwapResult(
            [.. results.SelectMany(part => part.Swapped)],
            [.. results.SelectMany(part => part.Left)],
            [.. results.SelectMany(part => part.ChangedRoots)]
        );
        var changedScenes = result.ChangedRoots.ToHashSet(ReferenceEqualityComparer.Instance);
        bool[] holding =
        [
            .. sceneEditors.Select(editor =>
                heldBy is not null
                && !changedScenes.Contains(editor.Scene)
                && HoldsObjectOf(editor.HistoryManager.GetRetainedOperations(), heldBy)
            ),
        ];
        if (result.ChangedRoots.Count == 0 && !holding.Contains(true))
            return new LoadedSceneSwapResult(result, []);

        var replacements = result.Swapped.ToDictionary(
            swapped => (object)swapped.Old,
            swapped => swapped.New,
            ReferenceEqualityComparer.Instance
        );
        var cleared = new List<EditViewModel>();
        for (int i = 0; i < sceneEditors.Length; i++)
        {
            EditViewModel editor = sceneEditors[i];
            if (selected[i] is { } old && FindReplacement(result, replacements, old) is { } replacement)
                Selection(editor).Select(replacement);

            if (!changedScenes.Contains(editor.Scene) && !holding[i])
                continue;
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
        ObjectSwapResult result,
        Dictionary<object, ICoreSerializable> replacements,
        CoreObject old
    )
    {
        if (replacements.TryGetValue(old, out ICoreSerializable? replacement))
            return replacement as CoreObject;
        foreach (ObjectSwap swap in result.Swapped)
        {
            if (!ContainsObject(swap.Old, old))
                continue;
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

    // Whether an operation a history keeps holds an object of the extension: the object it changes, the items it adds
    // or removes, or a value it sets, on a property or on a node's member. Undoing it would bring the old build back,
    // and it keeps that build loaded. An operation that keeps what it changes only in a closure (CustomOperation) cannot
    // be looked into.
    internal static bool HoldsObjectOf(IEnumerable<ChangeOperation> operations, Func<Type, bool> belongsToExtension)
    {
        // Operations share what they change, such as a scene that many edits were made in, so each object is looked into
        // once.
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (ChangeOperation operation in operations)
        {
            (object? target, IEnumerable<object?> items) = ChangeOperationTargets.Find(operation);
            IEnumerable<object?> values = operation switch
            {
                IUpdatePropertyValueOperation update => [update.OldValue, update.NewValue],
                UpdateNodeMemberOperation member => [member.OldValue, member.NewValue],
                _ => [],
            };
            if (
                items
                    .Append(target)
                    .Concat(values)
                    .Any(value => value is not null && Holds(value, belongsToExtension, seen))
            )
                return true;
        }

        return false;
    }

    // A value is looked into when it is saved with its members or items, as a list a node's member keeps is.
    private static bool Holds(object value, Func<Type, bool> belongsToExtension, HashSet<object> seen) =>
        belongsToExtension(value.GetType())
        || (
            value is ICoreSerializable or (System.Collections.IEnumerable and not string)
            && CoreSerializer.Visit(value, visit =>
                belongsToExtension(visit.Value.GetType()) ? CoreSerializationVisitAction.Stop
                : seen.Add(visit.Value) ? CoreSerializationVisitAction.Continue
                : CoreSerializationVisitAction.SkipChildren
            )
        );

    private static bool ContainsObject(object root, object value) =>
        CoreSerializer.Visit(root, visit => ReferenceEquals(visit.Value, value));

    private static IEditorSelection Selection(EditViewModel editor) => editor.GetRequiredService<IEditorSelection>();
}

// HistoryCleared: the scene editors whose undo history the swap cleared.
internal sealed record LoadedSceneSwapResult(ObjectSwapResult Objects, IReadOnlyList<EditViewModel> HistoryCleared);

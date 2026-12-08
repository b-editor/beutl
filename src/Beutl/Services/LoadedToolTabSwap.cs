using Avalonia.Threading;
using Beutl.ViewModels;

namespace Beutl.Services;

// Closes and reopens an extension's tool tabs in every editor of every window across a reload, in place, while the
// other tabs, the Agent tab included, stay as they are (b-editor/beutl#5385). A tab keeps what its context writes with
// WriteToJson, its place and its Id.
internal static class LoadedToolTabSwap
{
    // Call it before the package unloads: the tools' contexts are disposed, and their tabs hold their places.
    public static HeldToolTabs TakeOut(EditorService editors, Func<Type, bool> belongsToExtension)
    {
        ArgumentNullException.ThrowIfNull(editors);
        ArgumentNullException.ThrowIfNull(belongsToExtension);
        Dispatcher.UIThread.VerifyAccess();
        return new HeldToolTabs(
        [
            .. editors.TabItemsOfEveryWindow
                .Select(tab => tab.Context.Value)
                .OfType<EditViewModel>()
                .Where(editor => !editor.IsDisposingOrDisposed)
                .Distinct()
                .Select(editor => (editor, editor.DockHost.HoldToolTabs(belongsToExtension)))
                .Where(entry => entry.Item2.Count > 0)
        ]);
    }

    // Call it once the new build is loaded. Returns the tabs whose extension the build no longer has, which stay closed.
    public static IReadOnlyList<HeldToolTab> PutBack(HeldToolTabs held)
    {
        ArgumentNullException.ThrowIfNull(held);
        Dispatcher.UIThread.VerifyAccess();
        var missing = new List<HeldToolTab>();
        foreach ((EditViewModel editor, IReadOnlyList<HeldToolTab> tabs) in held.Editors)
        {
            // An editor closed in between took its places with it.
            if (editor.IsDisposingOrDisposed) continue;
            missing.AddRange(editor.DockHost.RestoreToolTabs(tabs));
        }

        return missing;
    }
}

// The tool tabs released in each editor, to open again once the new build is loaded.
internal sealed record HeldToolTabs(IReadOnlyList<(EditViewModel Editor, IReadOnlyList<HeldToolTab> Tabs)> Editors);

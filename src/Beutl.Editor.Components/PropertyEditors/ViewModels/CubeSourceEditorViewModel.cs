using Beutl.Editor.Components.PropertyEditors.LutLibrary;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Media.Source;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

public sealed class CubeSourceEditorViewModel(IPropertyAdapter<CubeSource?> property)
    : LocalFileSourceEditorViewModel<CubeSource>(property)
{
    private LutLibraryStore? _libraryStore;

    // Only tests point the library at a folder other than <BeutlHome>/luts, before it is first used.
    internal string? LibraryFolderPathOverride { get; set; }

    internal LutLibraryStore GetLibraryStore()
    {
        return _libraryStore ??= LutLibraryStore.GetShared(
            LibraryFolderPathOverride is { Length: > 0 } path
                ? path
                : Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "luts"));
    }

    public void SetValueAndCommit(CubeSource? oldValue, CubeSource? newValue)
    {
        if (!IsElementEditable) return;
        if (!EqualityComparer<CubeSource?>.Default.Equals(oldValue, newValue))
        {
            PlacedSceneInputEdits.Prepare(this);
            WriteValue(newValue);
            Commit();
        }
    }
}

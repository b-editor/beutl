using Avalonia.Platform.Storage;

namespace Beutl.Editor.Components.Helpers;

internal static class FolderPicker
{
    // The local path of the one folder that is picked, or null when there is none.
    public static async Task<string?> PickAsync(IStorageProvider storage, string? title, IStorageFolder? start = null)
    {
        IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}

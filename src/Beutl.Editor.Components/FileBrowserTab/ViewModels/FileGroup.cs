namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// Items below one heading, or without one. Folders are rows also where files are tiles.
internal sealed record FileGroup(string? Title, bool IsRows, IReadOnlyList<FileSystemItemViewModel> Items)
{
    public bool HasSameItems(FileGroup other)
        => Title == other.Title && IsRows == other.IsRows && Items.SequenceEqual(other.Items);
}

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// Items below one heading, or without one. Folders are rows also where files are tiles, and have columns there.
internal sealed record FileGroup(string? Title, bool IsRows, IReadOnlyList<FileSystemItemViewModel> Items, bool HasColumns = false)
{
    public bool HasSameItems(FileGroup other)
        => Title == other.Title && IsRows == other.IsRows && HasColumns == other.HasColumns && Items.SequenceEqual(other.Items);
}

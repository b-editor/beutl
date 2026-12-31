using Beutl.Editor.Services;

namespace Beutl.Editor.Components.LibraryTab.ViewModels;

// A category of a tab, or the results of one kind in a search. Without a title it has no heading.
internal sealed record LibrarySection(
    LibraryCategoryKey Key, string? Title, string? Description, IReadOnlyList<LibraryEntryViewModel> Items)
{
    public bool IsPinned { get; init; }

    // Easings show as a table, whose rows and columns stand for their names.
    public bool IsEasings => Items is [{ Kind: LibraryKind.Easings }, ..];

    public bool HasSameContent(LibrarySection other)
        => Key == other.Key && IsPinned == other.IsPinned && Title == other.Title && Description == other.Description
           && Items.SequenceEqual(other.Items);
}

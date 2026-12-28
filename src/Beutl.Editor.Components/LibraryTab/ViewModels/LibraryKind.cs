namespace Beutl.Editor.Components.LibraryTab.ViewModels;

// What one looks for in the library. Each kind has a tab.
internal enum LibraryKind
{
    Elements,
    Effects,
    Transitions,
    Audio,
    Easings,
    Nodes,
}

// A tab of the library: the entries of one kind, by category.
internal sealed class LibraryKindViewModel(LibraryKind kind, string id, string title)
{
    public LibraryKind Kind { get; } = kind;

    // The name that the settings and the usage data have for the tab.
    public string Id { get; } = id;

    public string Title { get; } = title;

    // With the pinned entries first, which are also in their categories.
    public CoreList<LibrarySection> Sections { get; } = [];

    public IEnumerable<LibraryEntryViewModel> Entries
        => Sections.Where(section => !section.IsPinned).SelectMany(section => section.Items);
}

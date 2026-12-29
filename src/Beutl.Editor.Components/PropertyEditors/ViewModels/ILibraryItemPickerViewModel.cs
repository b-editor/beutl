using Beutl.Controls.PropertyEditors;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// What the library item picker needs from a view model, whether it lists library types or files of its own.
internal interface ILibraryItemPickerViewModel : ISearchablePickerViewModel
{
    // Whether the items are listed under the headings of their sections.
    bool HasSections { get; }

    ReactiveProperty<bool> ShowAll { get; }

    bool CanShowAll { get; }

    bool HasReferencesTab { get; }

    bool ShowsOnlyReferences { get; }

    ReactiveCollection<PinnableLibraryItem> ReferenceItems { get; }

    // Whether a row of the list starts with a picture of the item.
    bool HasPictures { get; }

    // Whether the pictures move, so that the items can be shown as tiles too.
    bool HasThumbnails { get; }

    ReactiveProperty<bool> ShowTiles { get; }

    ReactiveProperty<bool> IsBusy { get; }
}

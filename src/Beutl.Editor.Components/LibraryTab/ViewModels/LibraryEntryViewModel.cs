using Avalonia.Input;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.LibraryTab.Views.LibraryViews;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Services;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.LibraryTab.ViewModels;

// One thing that the library offers. It shows a moving picture, the curve of an easing, a drawing, or an icon.
internal sealed class LibraryEntryViewModel(
    LibraryKind kind, LibraryItemViewModel item, string format, Type type, LibraryThumbnailSet? thumbnails, Easing? easing = null)
{
    public LibraryKind Kind { get; } = kind;

    // What a drag carries and a search looks through.
    public LibraryItemViewModel Item { get; } = item;

    // The library's format of what is added, and its implementation for that format.
    public string Format { get; } = format;

    public Type Type { get; } = type;

    public Easing? Easing { get; } = easing;

    public string DisplayName => Item.DisplayName;

    // In a row an easing is called by its family and its use, which leaves room for both.
    public string RowName { get; } = kind == LibraryKind.Easings ? EasingFamilies.GetRowName(type, item.DisplayName) : item.DisplayName;

    public string? Description => string.IsNullOrEmpty(Item.Description) ? null : Item.Description;

    // The name that the pickers of the property panel pin it by too.
    public string PinName { get; } = item.LibraryItemId ?? TypeFormat.ToString(type);

    public ReactivePropertySlim<bool> IsPinned { get; } = new();

    // Looked up when the entry is shown, on the UI thread. An extension may register an object before how it looks, so one
    // that is not there is looked for again.
    public IAnimatedThumbnailSource? Thumbnail
        => field ??= Easing == null && LibraryEntryLooks.FindIcon(Type) == null && Item.Data is LibraryItem libraryItem
            ? thumbnails?.GetSource(libraryItem, Type)
            : null;

    public LibraryDrawing? Drawing { get; } = LibraryEntryLooks.FindDrawing(type);

    // Shown when there is nothing else to show, or when the picture cannot be drawn.
    public Icon Icon => LibraryEntryLooks.FindIcon(Type) ?? LibraryEntryLooks.GetDefaultIcon(Kind, Type);

    // An element takes along what else its item is, such as the geometry of a shape. Everything else is only what its tab
    // shows, also when an extension offers an object with it.
    public DataTransfer? CreateDragData()
        => LibraryTreeDragHelper.CreateDragData(Item, Kind == LibraryKind.Elements ? null : Format);
}

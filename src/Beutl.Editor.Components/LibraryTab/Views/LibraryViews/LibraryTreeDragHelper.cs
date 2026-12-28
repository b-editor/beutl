using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

using Beutl.Editor.Components.LibraryTab.ViewModels;

namespace Beutl.Editor.Components.LibraryTab.Views.LibraryViews;

internal static class LibraryTreeDragHelper
{
    public static void Attach(TreeView treeView)
    {
        treeView.ContainerPrepared += OnItemContainerPrepared;
        treeView.ContainerClearing += OnItemContainerClearing;
    }

    private static void OnItemContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is TreeViewItem treeItem)
        {
            treeItem.AddHandler(InputElement.PointerPressedEvent, OnTreeViewPointerPressed, RoutingStrategies.Tunnel);
        }
    }

    private static void OnItemContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is TreeViewItem treeItem)
        {
            treeItem.RemoveHandler(InputElement.PointerPressedEvent, OnTreeViewPointerPressed);
        }
    }

    private static async void OnTreeViewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var treeView = (sender as Control)?.FindAncestorOfType<TreeView>();
        if (treeView == null) return;

        LibraryItemViewModel? item;
        if (e.GetCurrentPoint(treeView).Properties.IsLeftButtonPressed)
        {
            item = (e.Source as StyledElement)?.DataContext as LibraryItemViewModel;
            treeView.SelectedItem = item;
        }
        else
        {
            return;
        }

        if (item != null)
        {
            await StartDragAsync(e, item);
        }
    }

    internal static async Task StartDragAsync(PointerPressedEventArgs e, LibraryItemViewModel item)
    {
        if (CreateDragData(item) is { } data)
        {
            await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Copy);
        }
    }

    // With a format, the drag carries only that part of an item that has several.
    internal static DataTransfer? CreateDragData(LibraryItemViewModel item, string? format = null)
    {
        (DataFormat<string> Format, Type Type, string? LibraryItemId)[] arr = item.TryDragDrop()
            .Where(part => format == null || part.Format.Equals(DataFormat.CreateStringApplicationFormat(format)))
            .ToArray();
        if (arr.Length == 0)
            return null;

        var data = new DataTransfer();
        foreach ((DataFormat<string> dataFormat, Type type, string? libraryItemId) in arr)
        {
            data.Add(DataTransferItem.Create(dataFormat, TypeFormat.ToString(type)));
            if (libraryItemId != null)
            {
                data.Add(DataTransferItem.Create(BeutlDataFormats.LibraryItemId, libraryItemId));
            }
        }

        return data;
    }
}

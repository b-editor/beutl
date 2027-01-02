using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Xaml.Interactivity;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// ファイルブラウザアイテムのドラッグ開始を処理するBehavior。
// 一覧やツリーの項目テンプレートのBorderに適用して使用する。
public class FileItemDragBehavior : Behavior<Control>
{
    private const double DragThreshold = 5;
    private Point? _dragStartPoint;
    private PointerPressedEventArgs? _dragStartEvent;
    private FileSystemItemViewModel? _dragItem;
    private bool _isDragStarting;

    // Static so drags between file-browser tabs are also treated as moves.
    public static bool IsInternalDragInProgress { get; private set; }

    // A place is only a way to its folder, which a drag of the place must not move.
    internal static bool IsPlaceDragInProgress { get; private set; }

    protected override void OnAttached()
    {
        base.OnAttached();
        if (AssociatedObject != null)
        {
            AssociatedObject.PointerPressed += OnPointerPressed;
            AssociatedObject.PointerMoved += OnPointerMoved;
            AssociatedObject.PointerReleased += OnPointerReleased;
        }
    }

    protected override void OnDetaching()
    {
        if (AssociatedObject != null)
        {
            AssociatedObject.PointerPressed -= OnPointerPressed;
            AssociatedObject.PointerMoved -= OnPointerMoved;
            AssociatedObject.PointerReleased -= OnPointerReleased;
        }

        ResetDragState();
        base.OnDetaching();
    }

    private void ResetDragState()
    {
        _dragStartEvent = null;
        _dragStartPoint = null;
        _dragItem = null;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDragStarting)
        {
            ResetDragState();
        }
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (AssociatedObject == null)
            return;

        if (e.GetCurrentPoint(AssociatedObject).Properties.IsLeftButtonPressed
            && sender is Control { DataContext: FileSystemItemViewModel item }
            && item.CanDrag)
        {
            _dragStartEvent = e;
            _dragStartPoint = e.GetPosition(AssociatedObject);
            _dragItem = item;
        }
    }

    private async void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStartEvent == null || _dragStartPoint == null || _dragItem == null || _isDragStarting || AssociatedObject == null)
            return;

        if (!e.GetCurrentPoint(AssociatedObject).Properties.IsLeftButtonPressed)
        {
            ResetDragState();
            return;
        }

        Point currentPos = e.GetPosition(AssociatedObject);
        double dx = currentPos.X - _dragStartPoint.Value.X;
        double dy = currentPos.Y - _dragStartPoint.Value.Y;

        if (Math.Abs(dx) <= DragThreshold && Math.Abs(dy) <= DragThreshold)
            return;

        if (TopLevel.GetTopLevel(AssociatedObject) is not { StorageProvider: IStorageProvider storageProvider })
            return;

        PointerPressedEventArgs dragStartEvent = _dragStartEvent;
        _isDragStarting = true;
        IsInternalDragInProgress = true;
        IsPlaceDragInProgress = AssociatedObject.Classes.Contains("place");
        try
        {
            DataTransfer data = await CreateDragDataAsync(storageProvider, GetDraggedItems(GetViewModel(), _dragItem));

            // 外部アプリ（Finder/Explorer等）にMoveを要求させないため、ソース側ではCopyのみを許可する。
            // FileBrowserTab内部での移動は、ドロップハンドラ側で IsInternalDragInProgress を見て実施する。
            await DragDrop.DoDragDropAsync(dragStartEvent, data, DragDropEffects.Copy);
        }
        finally
        {
            ResetDragState();
            _isDragStarting = false;
            IsInternalDragInProgress = false;
            IsPlaceDragInProgress = false;
        }
    }

    internal static async Task<DataTransfer> CreateDragDataAsync(IStorageProvider storageProvider, IEnumerable<FileSystemItemViewModel> items)
    {
        var data = new DataTransfer();

        foreach (FileSystemItemViewModel item in items)
        {
            if (item.Entry.Scene != null)
            {
                data.Add(DataTransferItem.Create(BeutlDataFormats.Scene, item.FullPath));
                continue;
            }

            // Only a node graph takes it.
            if (NodeTemplateFolder.IsTemplate(item.FullPath))
            {
                data.Add(DataTransferItem.Create(BeutlDataFormats.GroupNodeTemplate, item.FullPath));
                continue;
            }

            IStorageItem? storageItem = item.IsDirectory
                ? await storageProvider.TryGetFolderFromPathAsync(item.FullPath) as IStorageItem
                : await storageProvider.TryGetFileFromPathAsync(item.FullPath);

            if (storageItem != null)
            {
                data.Add(DataTransferItem.CreateFile(storageItem));
            }
        }

        return data;
    }

    // All that is selected with the item, without the files that are gone.
    internal static FileSystemItemViewModel[] GetDraggedItems(FileBrowserTabViewModel? viewModel, FileSystemItemViewModel dragItem)
        => viewModel?.SelectedItems is { Count: > 1 } selected && selected.Contains(dragItem)
            ? [.. selected.Where(item => item.CanDrag)]
            : [dragItem];

    private FileBrowserTabViewModel? GetViewModel()
    {
        var parent = AssociatedObject;
        while (parent != null)
        {
            if (parent is UserControl { DataContext: FileBrowserTabViewModel vm })
                return vm;
            parent = parent.Parent as Control;
        }

        return null;
    }
}

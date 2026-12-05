using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Xaml.Interactivity;

namespace Beutl.Editor.Components.WebBrowserTab.Views;

// Lets a file the browser shows be dragged out to the timeline or another application: a saved file from the download
// history, or a file whose download button starts it. Apply it to the Border of the history item template, or to the
// download button with CreateDragData set. A press anywhere on the control can start the drag, including on its
// buttons; a press that does not move still reaches the button as a click.
internal sealed class BrowserDownloadDragBehavior : Behavior<Control>
{
    private const double DragThreshold = 5;
    private Point? _dragStartPoint;
    private PointerPressedEventArgs? _dragStartEvent;
    private string? _fileName;
    private bool _createDragData;
    private bool _isDragStarting;

    // Set by a control that has no saved file yet. It returns null when the drag should not start.
    internal Func<BrowserDownloadDragData?>? CreateDragData { get; set; }

    internal bool IsDragging => _isDragStarting;

    protected override void OnAttached()
    {
        base.OnAttached();
        if (AssociatedObject != null)
        {
            AssociatedObject.AddHandler(InputElement.PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
            AssociatedObject.AddHandler(InputElement.PointerMovedEvent, OnPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
            AssociatedObject.AddHandler(InputElement.PointerReleasedEvent, OnPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        }
    }

    protected override void OnDetaching()
    {
        if (AssociatedObject != null)
        {
            AssociatedObject.RemoveHandler(InputElement.PointerPressedEvent, OnPointerPressed);
            AssociatedObject.RemoveHandler(InputElement.PointerMovedEvent, OnPointerMoved);
            AssociatedObject.RemoveHandler(InputElement.PointerReleasedEvent, OnPointerReleased);
        }

        ResetDragState();
        base.OnDetaching();
    }

    private void ResetDragState()
    {
        _dragStartEvent = null;
        _dragStartPoint = null;
        _fileName = null;
        _createDragData = false;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (AssociatedObject == null)
            return;

        if (!e.GetCurrentPoint(AssociatedObject).Properties.IsLeftButtonPressed)
            return;

        if (CreateDragData != null)
        {
            _dragStartEvent = e;
            _dragStartPoint = e.GetPosition(AssociatedObject);
            _createDragData = true;
        }
        else if (AssociatedObject.DataContext is BrowserDownloadHistoryItem { FileExists: true } item)
        {
            _dragStartEvent = e;
            _dragStartPoint = e.GetPosition(AssociatedObject);
            _fileName = item.Record.FilePath;
        }
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDragStarting)
        {
            ResetDragState();
        }
    }

    private async void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragStartEvent == null || _dragStartPoint == null || _isDragStarting || AssociatedObject == null)
            return;

        if (!e.GetCurrentPoint(AssociatedObject).Properties.IsLeftButtonPressed)
        {
            ResetDragState();
            return;
        }

        Point currentPos = e.GetPosition(AssociatedObject);
        if (Math.Abs(currentPos.X - _dragStartPoint.Value.X) <= DragThreshold
            && Math.Abs(currentPos.Y - _dragStartPoint.Value.Y) <= DragThreshold)
            return;

        PointerPressedEventArgs dragStartEvent = _dragStartEvent;
        _isDragStarting = true;
        try
        {
            using DataTransfer? data = _createDragData ? CreatePendingDownloadData() : await CreateFileDataAsync();
            if (data == null) return;

            await DragDrop.DoDragDropAsync(dragStartEvent, data, DragDropEffects.Copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The file cannot be read, or the platform refused the drag.
        }
        finally
        {
            ResetDragState();
            _isDragStarting = false;
        }
    }

    private DataTransfer? CreatePendingDownloadData()
    {
        if (CreateDragData?.Invoke() is not { } download) return null;

        // The in-process record is kept on the text item: an in-process-only item has no native format,
        // and a drag without one does not start on macOS.
        DataTransferItem item = DataTransferItem.CreateText(download.SourceUrl);
        item.Set(BrowserDownloadDragData.Format, download);
        var data = new DataTransfer();
        data.Add(item);
        return data;
    }

    private async Task<DataTransfer?> CreateFileDataAsync()
    {
        if (_fileName == null || AssociatedObject == null) return null;

        if (TopLevel.GetTopLevel(AssociatedObject) is not { StorageProvider: { } storageProvider })
            return null;

        IStorageFile? file = await storageProvider.TryGetFileFromPathAsync(new Uri(Path.GetFullPath(_fileName)));
        if (file == null)
        {
            // The file was removed after the item was shown.
            return null;
        }

        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateFile(file));
        return data;
    }
}

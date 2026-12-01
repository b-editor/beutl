using System.Reactive.Disposables;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

using Beutl.Reactive;

namespace Beutl.Controls.PropertyEditors;

internal readonly struct ScrubHeaderHandlers(
    EventHandler<PointerPressedEventArgs> pressed,
    EventHandler<PointerReleasedEventArgs> released,
    EventHandler<PointerEventArgs> moved,
    EventHandler<PointerCaptureLostEventArgs> captureLost,
    RoutingStrategies routes)
{
    public void Subscribe(TextBlock? header, CompositeDisposable disposables)
    {
        if (header != null)
        {
            SubscribePointer(header, disposables);
            header.Cursor = PointerLockHelper.SizeWestEast;
        }
    }

    // For a control whose theme sets its cursor.
    public void SubscribePointer(Control control, CompositeDisposable disposables)
    {
        control.AddDisposableHandler(InputElement.PointerPressedEvent, pressed, routes)
            .DisposeWith(disposables);
        control.AddDisposableHandler(InputElement.PointerReleasedEvent, released, routes)
            .DisposeWith(disposables);
        control.AddDisposableHandler(InputElement.PointerMovedEvent, moved, routes)
            .DisposeWith(disposables);
        // Raised directly on each element that loses the capture, including when it leaves the tree.
        control.AddDisposableHandler(InputElement.PointerCaptureLostEvent, captureLost, RoutingStrategies.Direct)
            .DisposeWith(disposables);
    }
}

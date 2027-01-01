using System.Reactive.Linq;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Beutl.Services;

// What the user does with the pointer and the keys in any window of the application. Used on the UI thread.
internal static class UserInput
{
    static UserInput()
    {
        InputElement.PointerPressedEvent.RouteFinished.Subscribe(_ => SetPointer(isDown: true));
        InputElement.PointerReleasedEvent.RouteFinished.Subscribe(_ => SetPointer(isDown: false));
        // A drag and drop of the system ends without a release.
        InputElement.PointerMovedEvent.RouteFinished
            .Where(static e => IsPointerDown && e is PointerEventArgs { Properties: { IsLeftButtonPressed: false, IsRightButtonPressed: false, IsMiddleButtonPressed: false } })
            .Subscribe(_ => SetPointer(isDown: false));
        InputElement.PointerWheelChangedEvent.RouteFinished
            .Merge(InputElement.KeyDownEvent.RouteFinished.OfType<RoutedEventArgs>())
            .Subscribe(_ => Happened?.Invoke());
    }

    // The wheel, a key, or the start or the end of a press. A pointer that only moves is no input.
    public static event Action? Happened;

    public static bool IsPointerDown { get; private set; }

    private static void SetPointer(bool isDown)
    {
        IsPointerDown = isDown;
        Happened?.Invoke();
    }
}

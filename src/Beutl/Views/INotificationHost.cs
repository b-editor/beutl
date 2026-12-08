using Avalonia.Controls;

namespace Beutl.Views;

// The view that shows the notifications of its window: over its content, and once they have gone from there, in the list behind
// its bell. MainView in the main window, and SceneWindowView in the window of a scene.
internal interface INotificationHost
{
    Panel NotificationPanel { get; }

    Panel HiddenNotificationPanel { get; }
}

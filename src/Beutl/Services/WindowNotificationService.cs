using Avalonia.Controls;
using Beutl.Views;

namespace Beutl.Services;

// The notifications of a window, or of an editor, which show in the window that findWindow gives at that moment. One that
// cannot show there, as the window has not opened or has closed, is not lost: it goes on to fallback, which for a main window
// are the notifications of the application.
internal sealed class WindowNotificationService : INotificationService
{
    private readonly Func<Window?> _findWindow;
    private readonly INotificationService _fallback;
    private readonly NotificationService _own;

    // findWindow is called on any thread.
    public WindowNotificationService(Func<Window?> findWindow, INotificationService fallback)
    {
        _findWindow = findWindow;
        _fallback = fallback;
        _own = new NotificationService(
            new NotificationServiceHandler(
                () => findWindow() is { IsVisible: true } window ? MainWindows.FindNotificationHost(window) : null,
                fallback
            )
        );
    }

    public void Show(Notification notification)
    {
        // Without a window there is nothing to wait for.
        INotificationService service = _findWindow() is null ? _fallback : _own;
        service.Show(notification);
    }
}

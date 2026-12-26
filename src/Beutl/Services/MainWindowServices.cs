namespace Beutl.Services;

// The services of one main window: its notifications, and for everything else those of the application. What is made for the
// window gets these, such as its view models, its project and editor services and the windows it opens. What lives as long as
// the process gets the application's: it must not keep a window that has closed, and its notifications belong to none.
internal sealed class MainWindowServices(IServiceProvider application, INotificationService notifications)
    : IServiceProvider
{
    public object? GetService(Type serviceType) =>
        serviceType == typeof(INotificationService) ? notifications : application.GetService(serviceType);
}

using Avalonia.Controls;
using Beutl.Configuration;
using Beutl.Logging;
using Beutl.PackageTools.UI.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.PackageTools.UI.Views;

public partial class MainWindow : Window
{
    public MainWindow()
        : this(new GlobalConfiguration()) { }

    public MainWindow(GlobalConfiguration configuration)
    {
        BackRequested += (s, e) =>
        {
            e.Handled = true;
        };

        InitializeComponent();

        var viewmodel = new MainViewModel(configuration);
        bool disposeStarted = false;
        bool disposeCompleted = false;
        Closing += async (_, e) =>
        {
            if (disposeCompleted)
                return;

            e.Cancel = true;
            if (disposeStarted)
                return;

            disposeStarted = true;
            try
            {
                await viewmodel.DisposeAsync();
            }
            catch (Exception ex)
            {
                Log.CreateLogger<MainWindow>().LogWarning(ex, "Failed to dispose the main view model during shutdown.");
            }
            finally
            {
                disposeCompleted = true;
                Close();
            }
        };

        DataContext = viewmodel;
        frame.NavigationPageFactory = new MyNavigationPageFactory();
        frame.NavigateFromObject(viewmodel);
    }

    public sealed class MyNavigationPageFactory : IFANavigationPageFactory
    {
        public Control GetPage(Type srcType)
        {
            return null!;
        }

        public Control GetPageFromObject(object target)
        {
            return target switch
            {
                MainViewModel => new DisplayPackagesPage() { DataContext = target },
                InstallViewModel => new InstallPage() { DataContext = target },
                UninstallViewModel => new UninstallPage() { DataContext = target },
                ResultViewModel => new ResultPage() { DataContext = target },
                CleanViewModel => new CleanPage() { DataContext = target },
                _ => null!,
            };
        }
    }
}

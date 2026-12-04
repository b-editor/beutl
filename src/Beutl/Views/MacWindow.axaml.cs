using Avalonia.Controls;
using Beutl.Helpers;
using Beutl.ViewModels;

namespace Beutl.Views;

public sealed partial class MacWindow : Window
{
    private readonly CompositeDisposable _menuDisposables = [];
    private readonly MainWindowCloseGuard _closeGuard;
    private MacOSTitleBar? _titleBar;

    public MacWindow()
    {
        if (OperatingSystem.IsMacOS())
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = WindowPlacement.TitleBarHeight;
        }

        InitializeComponent();
        _closeGuard = new MainWindowCloseGuard(this, mainView);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _titleBar ??= MacOSTitleBar.TryAttach(this);
        WindowPlacement.FitToWorkingArea(this);

        mainView.Focus();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _menuDisposables.Clear();
        if (DataContext is MainViewModel viewModel)
        {
            WindowPlacement.Restore(this, viewModel.Configuration.ViewConfig);
            MainMenuBuilder.AddMenus(NativeMenu.GetMenu(this)!, viewModel.MenuItems, this, _menuDisposables);
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_closeGuard.CancelClosing(e))
            return;

        base.OnClosing(e);
        if (DataContext is MainViewModel viewModel)
            WindowPlacement.Save(this, viewModel.Configuration.ViewConfig);
    }
}

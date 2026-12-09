using Avalonia;
using Avalonia.Controls;
using Beutl.Helpers;
using Beutl.Services;
using Beutl.ViewModels;
using FluentAvalonia.UI.Windowing;

namespace Beutl.Views;

// The window of a scene of its own (#5306). It is independent on the desktop: it has no owner, so it can go behind the main
// window, to another screen and to full screen, and only its life follows the main window that has its project, as that of the
// presentation window does. It hides while the main window shows another project, and closing it gives the scene back.
internal sealed class SceneWindow : FAAppWindow
{
    private SceneWindowView? _view;
    private readonly CompositeDisposable _menuDisposables = [];
    private IDisposable? _state;
    private MacOSTitleBar? _titleBar;
    private bool _givesBack = true;
    private bool _shown;
    private bool _closing;
    private bool _closed;

    public SceneWindow()
    {
        Width = 1280;
        Height = 720;
        Icon = new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.AssetLoader.Open(new Uri("avares://Beutl.Controls/Assets/logo.png")));
        Bind(BackgroundProperty, this.GetResourceObservable("MainWindowBackground"));
        if (OperatingSystem.IsMacOS())
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = WindowPlacement.TitleBarHeight;
        }
        else
        {
            TitleBar.Height = WindowPlacement.TitleBarHeight;
            ExtendClientAreaTitleBarHeightHint = TitleBar.Height;
        }
    }

    // The main window that has the scene's project. Activating this window is using that one.
    internal Window? MainWindow { get; set; }

    // Made with its view model, and not with the window, which a test makes in the designer's mode.
    internal SceneWindowView View => _view ??= CreateView();

    private SceneWindowView CreateView()
    {
        var view = new SceneWindowView();
        Content = view;
        return view;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        View.SetViewModel(DataContext as SceneWindowViewModel);
        _state?.Dispose();
        _state = null;
        _menuDisposables.Clear();
        if (DataContext is not SceneWindowViewModel viewModel)
            return;

        _menuDisposables.Add(Bind(TitleProperty, viewModel.Title.Select(static title => (string?)title)));
        _state = viewModel.Scene.State.Subscribe(OnStateChanged);
        viewModel.Scene.GiveBackRequested += Close;
        _menuDisposables.Add(Disposable.Create(() => viewModel.Scene.GiveBackRequested -= Close));
        if (OperatingSystem.IsMacOS())
        {
            var menu = new NativeMenu();
            MainMenuBuilder.AddMenus(menu, viewModel.MenuItems, this, _menuDisposables);
            NativeMenu.SetMenu(this, menu);
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _shown = true;
        _titleBar ??= MacOSTitleBar.TryAttach(this);
        WindowPlacement.FitToWorkingArea(this);
        // One that opens again with its project, in the background, takes the focus once the user comes to it. Avalonia has
        // one focus for all windows, and the main window has it.
        if (ShowActivated)
            _view?.Focus();
        else
            Activated += FocusOnFirstActivation;
    }

    private void FocusOnFirstActivation(object? sender, EventArgs e)
    {
        Activated -= FocusOnFirstActivation;
        // Unless the user has clicked something here, which has the focus by then.
        if (FocusManager?.GetFocusedElement() is not Visual focused || TopLevel.GetTopLevel(focused) != this)
            _view?.Focus();
    }

    private void OnStateChanged(SceneInItsOwnWindowState state)
    {
        // While it closes, the scene that it gives back is gone from here too.
        if (_closed || _closing)
            return;

        switch (state)
        {
            // With its project, without taking the keyboard from the main window, where the user has switched back to it. Only
            // one that has been on the screen: the first time, MainWindows shows it once it has placed it.
            case SceneInItsOwnWindowState.Shown when _shown && !IsVisible && PlatformImpl is not null:
                bool showActivated = ShowActivated;
                SetCurrentValue(ShowActivatedProperty, false);
                try
                {
                    Show();
                }
                finally
                {
                    SetCurrentValue(ShowActivatedProperty, showActivated);
                }

                break;
            case SceneInItsOwnWindowState.Hidden when IsVisible:
                Hide();
                break;
            // Its scene was removed from the project, or the project closed: there is nothing to give back.
            case SceneInItsOwnWindowState.Gone:
                _givesBack = false;
                Close();
                break;
        }
    }

    // When the main window closes, the scene goes with it.
    internal void CloseWithMainWindow()
    {
        _givesBack = false;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The editor area lets go of the editor before the main window takes it: one editor has one dock control. Before the
        // Closing event too, which the dock control of the editor takes for the end of its floating tool windows.
        _closing = true;
        _view?.ReleaseEditor();
        UpdateLayout();
        base.OnClosing(e);
        if (e.Cancel)
        {
            _closing = false;
            _view?.FollowEditor();
            return;
        }

        if (DataContext is SceneWindowViewModel viewModel)
            viewModel.Main.EditorService.GiveBack(viewModel.Scene, select: _givesBack);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _state?.Dispose();
        _state = null;
        _menuDisposables.Dispose();
        base.OnClosed(e);
    }
}

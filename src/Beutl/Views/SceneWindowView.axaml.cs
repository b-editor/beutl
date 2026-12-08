using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using FluentAvalonia.UI.Windowing;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings.Extensions;

namespace Beutl.Views;

// The content of the window of a scene (#5306). It shows the editor of its scene, and has the commands of the window, with
// their dialogs and pickers, which act on that scene.
public sealed partial class SceneWindowView : UserControl, INotificationHost
{
    private readonly CompositeDisposable _disposables = [];
    private IDisposable? _editor;
    private SceneWindowViewModel? _viewModel;
    private bool _attachedCommands;

    public SceneWindowView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, TabSwitcherOverlay.HandleKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, TabSwitcherOverlay.HandleKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        ((Avalonia.Controls.Primitives.PopupFlyoutBase)OpenNotificationsButton.Flyout!).Opening += OnNotificationsFlyoutOpening;
        if (MainView.UseMacOSTitleBarForTesting ?? OperatingSystem.IsMacOS())
        {
            // The native menu bar has the menus, and the traffic lights take the left end.
            WindowIcon.IsVisible = false;
            MenuBar.IsVisible = false;
            Titlebar.Height = WindowPlacement.TitleBarHeight;
            Titlebar.ColumnDefinitions[0].MinWidth = 80;
            NotificationPanel.Margin = new(0, WindowPlacement.TitleBarHeight + 8, 8, 0);
            Titlebar.PointerPressed += (_, e) =>
            {
                if (TopLevel.GetTopLevel(this) is Window { WindowState: not WindowState.FullScreen } window)
                {
                    if (e.ClickCount == 2)
                        WindowCommandHandlers.ToggleZoom(this);
                    else
                        window.BeginMoveDrag(e);
                }
            };
        }
    }

    Panel INotificationHost.NotificationPanel => NotificationPanel;

    Panel INotificationHost.HiddenNotificationPanel => HiddenNotificationPanel;

    // The editor area, for the window to let go of the editor before the main window takes it.
    internal EditorHostView EditorArea => EditorHost;

    // Lets go of the editor, before the scene goes back to the main window. Nothing it shows follows the scene any more, until
    // FollowEditor.
    internal void ReleaseEditor()
    {
        _editor?.Dispose();
        _editor = null;
        EditorHost.DataContext = null;
    }

    internal void FollowEditor()
    {
        if (_editor is null && _viewModel is { } viewModel)
            _editor = viewModel.Editor.Subscribe(editor => EditorHost.DataContext = editor);
    }

    // The window gives it its view model itself: the content of a window that is not shown yet is told of no inherited data
    // context.
    internal void SetViewModel(SceneWindowViewModel? viewModel)
    {
        if (ReferenceEquals(viewModel, _viewModel))
            return;

        _disposables.Clear();
        ReleaseEditor();
        _viewModel = viewModel;
        DataContext = viewModel;
        if (viewModel is null)
            return;

        new WindowCommandHandlers(
                this,
                viewModel.Commands,
                viewModel.Main.Services.GetRequiredService<INotificationService>(),
                viewModel.Main.ToolWindows)
            .AddTo(_disposables);
        MainMenuBuilder.AddMenus(MenuBar, viewModel.MenuItems, _disposables);
        FollowEditor();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is FAAppWindow window && !(MainView.UseMacOSTitleBarForTesting ?? OperatingSystem.IsMacOS()))
        {
            // As in the main window: the title bar is part of the content, beside the caption buttons that Avalonia draws.
            window.TitleBar.ExtendsContentIntoTitleBar = true;
            Titlebar.Margin = new Thickness(0, 0, OperatingSystem.IsWindows() ? 140 : 0, 0);
            WindowDecorationProperties.SetElementRole(Titlebar, WindowDecorationsElementRole.TitleBar);
            NotificationPanel.Margin = new(0, window.TitleBar.Height + 8, 8, 0);
        }

        // The commands of the window, for its keys. Once: the handler stays with the view.
        if (!_attachedCommands && _viewModel is { } viewModel)
        {
            _attachedCommands = true;
            viewModel.Main.ContextCommandManager.Attach(this, MainViewExtension.Instance);
        }
    }

    // With no notification there is nothing to show, so the bell opens no flyout.
    private void OnNotificationsFlyoutOpening(object? sender, EventArgs e)
    {
        if (HiddenNotificationPanel.Children.Count == 0 && e is System.ComponentModel.CancelEventArgs cancel)
            cancel.Cancel = true;
    }
}

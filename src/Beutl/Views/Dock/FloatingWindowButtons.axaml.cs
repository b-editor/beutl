using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Views.Dock;

// The buttons of a floating window, at the right end of the row of its tabs.
internal sealed partial class FloatingWindowButtons : UserControl
{
    // The tabs beside them stay clear of it.
    public const double RoomWidth = 100;

    private IDisposable? _windowState;

    public FloatingWindowButtons()
    {
        InitializeComponent();
    }

    private FloatingToolWindow? Window => TopLevel.GetTopLevel(this) as FloatingToolWindow;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _windowState = Window
            ?.GetObservable(Avalonia.Controls.Window.WindowStateProperty)
            .Subscribe(OnWindowStateChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _windowState?.Dispose();
        _windowState = null;
    }

    private void OnWindowStateChanged(WindowState state)
    {
        bool isMaximized = state == WindowState.Maximized;
        string name = isMaximized ? Strings.RestoreWindow : Strings.MaximizeWindow;
        MaximizeIcon.Icon = isMaximized ? Icon.SquareMultiple : Icon.Maximize;
        ToolTip.SetTip(MaximizeButton, name);
        AutomationProperties.SetName(MaximizeButton, name);
    }

    private void OnDockClick(object? sender, RoutedEventArgs e) => Window?.DockBack();

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) => WindowCommandHandlers.ToggleZoom(this);

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Window?.CloseTabs();
}

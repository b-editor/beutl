using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;

namespace Beutl.Views;

/// <summary>
/// Keeps the content of a tool tab working while another tab is in front of it, for an agent that uses the tool.
/// </summary>
/// <remarks>
/// A tab that is not in front is out of the visual tree, where a web view is not created and the page of one that
/// exists stops drawing and slows its timers down. So the content is put into the main window, beyond its edge,
/// until its own tab takes it back or this is disposed.
/// </remarks>
internal sealed class BackgroundToolContent : IDisposable
{
    private const double BeyondTheWindow = -20_000;
    private static readonly Size s_defaultSize = new(1024, 768);

    private readonly Control _content;
    private readonly Func<TopLevel?> _getTopLevel;
    private ContentControl? _host;

    // The tab of a scene that is not shown still holds its content, and gets it back when the scene is shown again.
    private ContentControl? _owner;
    private object? _ownerContext;
    private bool _disposed;

    public BackgroundToolContent(Control content, Func<TopLevel?>? getTopLevel = null)
    {
        _content = content;
        _getTopLevel = getTopLevel ?? AppHelper.GetTopLevel;
        _content.DetachedFromVisualTree += OnContentDetached;
        Park();
    }

    internal bool IsParked => _host != null;

    // A tab switch detaches the content before the new place takes it, so look once it is done.
    private void OnContentDetached(object? sender, VisualTreeAttachmentEventArgs e) => Dispatcher.UIThread.Post(Park);

    private void Park()
    {
        if (
            _disposed
            || _host != null
            || _content.IsAttachedToVisualTree()
            || _getTopLevel() is not { } topLevel
            || OverlayLayer.GetOverlayLayer(topLevel) is not { } layer
        )
        {
            return;
        }

        if (_content.Parent is ContentControl owner)
        {
            _owner = owner;
            _ownerContext = owner.DataContext;
            Release(owner);
            owner.AttachedToVisualTree += OnOwnerAttached;
        }

        // The page keeps the size it had, so that it does not lay itself out anew with each tab switch.
        Size size = _content.Bounds.Size;
        if (size.Width < 320 || size.Height < 240)
            size = s_defaultSize;
        _host = new ContentControl
        {
            Width = size.Width,
            Height = size.Height,
            Focusable = false,
            IsHitTestVisible = false,
            Content = _content,
        };
        KeyboardNavigation.SetTabNavigation(_host, KeyboardNavigationMode.None);
        AutomationProperties.SetAccessibilityView(_host, AccessibilityView.Raw);
        Canvas.SetLeft(_host, BeyondTheWindow);
        _host.PropertyChanged += OnHostPropertyChanged;
        layer.Children.Add(_host);
    }

    // The content's own tab came to the front and took it.
    private void OnHostPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ContentControl.ContentProperty && e.NewValue == null)
            RemoveHost();
    }

    private void OnOwnerAttached(object? sender, VisualTreeAttachmentEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_owner?.IsAttachedToVisualTree() == true)
                GiveBack();
        });

    private void GiveBack()
    {
        ContentControl? owner = _owner;
        object? context = _ownerContext;
        if (_host is not { } host)
            return;
        Release(host);
        RemoveHost();
        if (owner is { Content: null } && ReferenceEquals(owner.DataContext, context))
            owner.Content = _content;
    }

    // A presenter out of the logical tree does not let its child go by itself.
    private void Release(ContentControl holder)
    {
        holder.Content = null;
        if (_content.GetVisualParent() is ContentPresenter presenter)
            presenter.UpdateChild();
    }

    private void RemoveHost()
    {
        if (_owner != null)
            _owner.AttachedToVisualTree -= OnOwnerAttached;
        _owner = null;
        _ownerContext = null;
        if (_host is not { } host)
            return;
        _host = null;
        host.PropertyChanged -= OnHostPropertyChanged;
        (host.Parent as Panel)?.Children.Remove(host);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _content.DetachedFromVisualTree -= OnContentDetached;
        GiveBack();
    }
}

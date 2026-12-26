using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.ViewModels.Dock;

namespace Beutl.Views;

/// <summary>
/// Hosts the Control produced by a <see cref="BeutlToolDockable"/>'s underlying
/// <see cref="IToolContext"/> via its <see cref="ToolTabExtension"/>.
/// </summary>
public sealed class ToolTabContent : ContentControl
{
    public ToolTabContent()
    {
        AddHandler(PointerPressedEvent, (_, _) => RecordInteraction(), RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, (_, _) => RecordInteraction(), RoutingStrategies.Bubble);
    }

    private void RecordInteraction()
    {
        if (DataContext is BeutlToolDockable dockable)
            dockable.RecordInteraction();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is null)
        {
            Content = null;
            return;
        }

        if (DataContext is not BeutlToolDockable dockable)
        {
            Content = CreateErrorContent();
            return;
        }

        if (dockable.IsDisposed)
        {
            Content = null;
            return;
        }

        if (GetOrCreateContent(dockable) is not { } control)
        {
            Content = CreateErrorContent();
            return;
        }

        if (
            control.Parent is ContentControl previousOwner
            && !ReferenceEquals(previousOwner, this)
            && ReferenceEquals(previousOwner.Content, control)
        )
        {
            previousOwner.Content = null;
        }

        Content = control;
    }

    // The content the tab shows: its own one where the tool keeps it across tab switches, else a new one.
    internal static Control? GetOrCreateContent(BeutlToolDockable dockable)
    {
        ToolTabExtension extension = dockable.ToolContext.Extension;
        if (extension.ReuseContentAcrossActivation && dockable.ToolContent is { } existing)
            return existing;

        Control? control = ExtensionGuard.Call(extension, dockable.Notifications, () =>
            extension.TryCreateContent(dockable.EditViewModel, out Control? content) ? content : null
        );
        if (control is null)
            return null;

        var cm = AppHelper.GetContextCommandManager?.Invoke();
        cm?.Attach(control, extension);
        control.DataContext = dockable.ToolContext;
        dockable.TrackContent(control);
        if (extension.ReuseContentAcrossActivation)
            dockable.ToolContent = control;
        return control;
    }

    private static TextBlock CreateErrorContent()
    {
        return new TextBlock
        {
            Text = $"""
                Error:
                    {MessageStrings.CannotDisplayContext}
                """,
        };
    }
}

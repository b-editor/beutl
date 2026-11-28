using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Logging;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.Views;

internal sealed partial class AgentSurfaceView : UserControl
{
    public static readonly StyledProperty<AgentUiSurface?> SurfaceProperty =
        AvaloniaProperty.Register<AgentSurfaceView, AgentUiSurface?>(nameof(Surface));

    private static readonly ILogger s_logger = Log.CreateLogger<AgentSurfaceView>();

    public AgentSurfaceView()
    {
        InitializeComponent();
    }

    public AgentUiSurface? Surface
    {
        get => GetValue(SurfaceProperty);
        set => SetValue(SurfaceProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SurfaceProperty)
            Rebuild();
    }

    private void Rebuild()
    {
        AgentUiSurface? surface = Surface;
        if (surface is null)
        {
            TitleText.Text = string.Empty;
            SubtitleText.Text = string.Empty;
            SubtitleText.IsVisible = false;
            BadgeText.Text = string.Empty;
            BadgeBorder.IsVisible = false;
            BodyHost.Content = null;
            ActionsPanel.Children.Clear();
            ActionsPanel.IsVisible = false;
            return;
        }

        TitleText.Text = surface.Title;
        AutomationProperties.SetName(SurfaceCard, surface.Title);

        bool hasSubtitle = !string.IsNullOrWhiteSpace(surface.Subtitle);
        SubtitleText.Text = surface.Subtitle ?? string.Empty;
        SubtitleText.IsVisible = hasSubtitle;

        bool hasBadge = !string.IsNullOrWhiteSpace(surface.Badge);
        BadgeText.Text = surface.Badge ?? string.Empty;
        BadgeBorder.IsVisible = hasBadge;

        BodyHost.Content = AgentUiNodeRendererRegistry.Default.Render(surface.Body, OnActionInvoked);

        ActionsPanel.Children.Clear();
        if (surface.Actions is { Count: > 0 } actions)
        {
            foreach (var action in actions)
                ActionsPanel.Children.Add(BuiltInAgentUiNodeRenderer.CreateActionButton(action, OnActionInvoked));
            ActionsPanel.IsVisible = true;
        }
        else
        {
            ActionsPanel.IsVisible = false;
        }
    }

    private async void OnActionInvoked(AgentUiAction action, Control source)
    {
        try
        {
            if (action is AgentUiCopyAction copy)
            {
                if (!await AgentClipboardHelper.TryCopyTextAsync(source, copy.Text, s_logger, "Could not copy Generative UI text."))
                    return;

                if (source is Button { Content: Panel panel }
                    && panel.Children.OfType<FluentIcon>().FirstOrDefault() is { Icon: Icon.Copy } icon)
                {
                    icon.Icon = Icon.Checkmark;
                    await Task.Delay(TimeSpan.FromSeconds(1));
                    if (icon.Icon == Icon.Checkmark)
                        icon.Icon = Icon.Copy;
                }
                return;
            }

            if (this.FindAncestorOfType<AgentTimelineView>() is { DataContext: AgentTabViewModel vm })
            {
                await vm.ExecuteSurfaceActionAsync(action);
                if (action is AgentUiPromptAction)
                    this.FindAncestorOfType<AgentTabView>()?.FocusComposer();
            }
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not execute an agent Generative UI action.");
        }
    }
}

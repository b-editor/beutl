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
    public static readonly StyledProperty<AgentUiSurface?> SurfaceProperty = AvaloniaProperty.Register<
        AgentSurfaceView,
        AgentUiSurface?
    >(nameof(Surface));

    private static readonly ILogger s_logger = Log.CreateLogger<AgentSurfaceView>();
    private readonly AgentUiSurfaceChoices _localChoices = new();

    // A promoted card keeps its choices in the thread and a tool row's card in its tool; only a bare view keeps its own.
    private AgentUiSurfaceChoices CurrentChoices =>
        DataContext switch
        {
            AgentSurfaceItem item => item.Choices,
            AgentToolItem tool => tool.SurfaceChoices,
            _ => _localChoices,
        };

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

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // Another item can carry an equal surface record, which does not change Surface.
        if (Surface is not null)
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
        ToolTip.SetTip(SubtitleText, hasSubtitle ? surface.Subtitle : null);

        bool hasBadge = !string.IsNullOrWhiteSpace(surface.Badge);
        BadgeText.Text = surface.Badge ?? string.Empty;
        BadgeBorder.IsVisible = hasBadge;

        var item = DataContext as AgentSurfaceItem;
        // A card inside a tool row has the tool as its DataContext; it resolves images against the same project.
        string? projectDirectory = item?.ProjectDirectory ?? (DataContext as AgentToolItem)?.ProjectDirectory;
        var services = new AgentUiSurfaceServices(
            CurrentChoices,
            projectDirectory,
            ApplyOptionAsync,
            CompleteFormAsync,
            GetFrameRate,
            surface.Title
        );
        BodyHost.Content = AgentUiNodeRenderer.Render(surface.Body, OnActionInvoked, services);

        ActionsPanel.Children.Clear();
        if (surface.Actions is { Count: > 0 } actions)
        {
            foreach (var action in actions)
                ActionsPanel.Children.Add(AgentUiNodeRenderer.CreateActionButton(action, OnActionInvoked));
            ActionsPanel.IsVisible = true;
        }
        else
        {
            ActionsPanel.IsVisible = false;
        }
    }

    private async Task<bool> ApplyOptionAsync(AgentUiOption option)
    {
        try
        {
            if (AgentLiveCard.FindOwner(this) is not { } vm)
                return false;

            // Without its own action an option goes back to the agent as the user's selection.
            AgentUiAction action = option.Action
                ?? new AgentUiPromptAction(
                    option.Title,
                    string.Format(
                        CultureInfo.CurrentCulture,
                        AgentStrings.SurfaceOptionPrompt,
                        option.Title,
                        option.Id,
                        Surface?.Title
                    )
                );
            AgentUiSurfaceChoices choices = CurrentChoices;
            bool applied = await vm.ApplySurfaceOptionAsync(
                DataContext as AgentTimelineItemViewModel,
                choices,
                option,
                action
            );
            if (applied && action is AgentUiPromptAction)
                this.FindAncestorOfType<AgentTabView>()?.FocusComposer();
            return applied;
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not apply an option of an agent Generative UI card.");
            return false;
        }
    }

    private async Task<bool> CompleteFormAsync(AgentUiFormResult result, string label, string prompt)
    {
        try
        {
            if (AgentLiveCard.FindOwner(this) is not { } vm)
                return false;

            AgentUiSurfaceChoices choices = CurrentChoices;
            bool sent = await vm.CompleteSurfaceFormAsync(
                DataContext as AgentSurfaceItem,
                choices,
                result,
                label,
                prompt
            );
            if (sent)
                this.FindAncestorOfType<AgentTabView>()?.FocusComposer();
            return sent;
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not send the answers of an agent Generative UI form.");
            return false;
        }
    }

    private Rational GetFrameRate() => AgentLiveCard.FindOwner(this)?.SurfaceFrameRate ?? new Rational(30, 1);

    private async void OnActionInvoked(AgentUiAction action, Control source)
    {
        try
        {
            if (action is AgentUiCopyAction copy)
            {
                if (
                    !await AgentClipboardHelper.TryCopyTextAsync(
                        source,
                        copy.Text,
                        s_logger,
                        "Could not copy Generative UI text."
                    )
                )
                    return;

                if (
                    (source as Button)?.Content switch
                    {
                        FluentIcon only => only,
                        Panel panel => panel.Children.OfType<FluentIcon>().FirstOrDefault(),
                        _ => null,
                    } is
                    { Icon: Icon.Copy } icon
                )
                {
                    await AgentClipboardHelper.ShowCopiedAsync(icon);
                }
                return;
            }

            if (AgentLiveCard.FindOwner(this) is { } vm)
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

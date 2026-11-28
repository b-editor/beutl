using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.Views;

internal interface IAgentUiNodeRenderer
{
    bool CanRender(AgentUiNode node);

    Control Render(AgentUiNode node, AgentUiRenderContext context);
}

internal sealed class AgentUiRenderContext(
    Func<AgentUiNode, Control> renderChild, Action<AgentUiAction, Control> invokeAction, AgentUiSurfaceServices services)
{
    public Control RenderChild(AgentUiNode node) => renderChild(node);

    public void InvokeAction(AgentUiAction action, Control source) => invokeAction(action, source);

    public AgentUiSurfaceServices Services { get; } = services;
}

// Submits or skips a form: result is what the card keeps and prompt the message the agent gets. Returns false when it
// was refused, such as while the composer holds a draft.
internal delegate Task<bool> AgentUiCompleteForm(AgentUiFormResult result, string label, string prompt, Control source);

// What node views get from the card they are on besides running plain actions: the options applied on it, where
// relative image paths resolve, how to apply an option, and for a form how to finish it and the frame rate it reads
// timecodes at.
internal sealed class AgentUiSurfaceServices
{
    private readonly Func<AgentUiOption, Control, Task<bool>> _applyOption;
    private readonly AgentUiCompleteForm _completeForm;
    private readonly Func<Rational> _frameRate;

    public AgentUiSurfaceServices(
        AgentUiSurfaceChoices choices, string? projectDirectory, Func<AgentUiOption, Control, Task<bool>> applyOption)
        : this(choices, projectDirectory, applyOption, null, null, null)
    {
    }

    // Without completeForm, finishing a form only marks it; without frameRate, timecodes are read at 30 fps.
    public AgentUiSurfaceServices(
        AgentUiSurfaceChoices choices, string? projectDirectory, Func<AgentUiOption, Control, Task<bool>> applyOption,
        AgentUiCompleteForm? completeForm, Func<Rational>? frameRate, string? surfaceTitle)
    {
        Choices = choices;
        ProjectDirectory = projectDirectory;
        SurfaceTitle = surfaceTitle;
        _applyOption = applyOption;
        _completeForm = completeForm ?? ((result, _, _, _) =>
        {
            choices.CompleteForm(result);
            return Task.FromResult(true);
        });
        _frameRate = frameRate ?? (() => new Rational(30, 1));
    }

    public AgentUiSurfaceChoices Choices { get; }
    public string? ProjectDirectory { get; }
    public string? SurfaceTitle { get; }
    public Rational FrameRate => _frameRate();

    public Task<bool> ApplyOptionAsync(AgentUiOption option, Control source) => _applyOption(option, source);

    public Task<bool> CompleteFormAsync(AgentUiFormResult result, string label, string prompt, Control source)
        => _completeForm(result, label, prompt, source);

    // For a card shown on its own: applying an option or finishing a form only marks it.
    public static AgentUiSurfaceServices Standalone()
    {
        var choices = new AgentUiSurfaceChoices();
        return new AgentUiSurfaceServices(choices, null, (option, _) =>
        {
            choices.Choose(option.Id);
            return Task.FromResult(true);
        });
    }
}

internal sealed class AgentUiNodeRendererRegistry
{
    private readonly List<IAgentUiNodeRenderer> _renderers = [];

    public static AgentUiNodeRendererRegistry Default { get; } = CreateDefault();

    public AgentUiNodeRendererRegistry(IEnumerable<IAgentUiNodeRenderer>? renderers = null)
    {
        if (renderers is not null)
            _renderers.AddRange(renderers);
    }

    public void Register(IAgentUiNodeRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        _renderers.Add(renderer);
    }

    public Control Render(AgentUiNode node, Action<AgentUiAction, Control> invokeAction)
        => Render(node, invokeAction, AgentUiSurfaceServices.Standalone());

    public Control Render(AgentUiNode node, Action<AgentUiAction, Control> invokeAction, AgentUiSurfaceServices services)
    {
        AgentUiRenderContext? context = null;
        context = new AgentUiRenderContext(child => RenderCore(child, context!), invokeAction, services);
        return RenderCore(node, context);
    }

    private Control RenderCore(AgentUiNode node, AgentUiRenderContext context)
    {
        foreach (var renderer in _renderers)
        {
            if (renderer.CanRender(node))
                return renderer.Render(node, context);
        }

        return new TextBlock
        {
            Text = node.GetType().Name,
            Classes = { "agent-caption" },
            TextWrapping = TextWrapping.Wrap
        };
    }

    private static AgentUiNodeRendererRegistry CreateDefault() => new(
    [
        new BuiltInAgentUiNodeRenderer(),
        new AgentPropertyEditorNodeRenderer(),
        new AgentOptionGalleryNodeRenderer(),
        new AgentCompareNodeRenderer(),
        new AgentEasingNodeRenderer(),
        new AgentFormNodeRenderer(),
        new AgentToolNodeRenderer()
    ]);
}

internal sealed class AgentToolNodeRenderer : IAgentUiNodeRenderer
{
    public bool CanRender(AgentUiNode node) => node is AgentUiToolNode;

    public Control Render(AgentUiNode node, AgentUiRenderContext context)
        => new AgentEmbeddedToolCard((AgentUiToolNode)node, context.InvokeAction);
}

internal sealed class AgentFormNodeRenderer : IAgentUiNodeRenderer
{
    public bool CanRender(AgentUiNode node) => node is AgentUiFormNode;

    public Control Render(AgentUiNode node, AgentUiRenderContext context)
        => new AgentFormCard((AgentUiFormNode)node, context.Services);
}

internal sealed class AgentEasingNodeRenderer : IAgentUiNodeRenderer
{
    public bool CanRender(AgentUiNode node) => node is AgentUiEasingNode;

    public Control Render(AgentUiNode node, AgentUiRenderContext context)
        => new AgentEasingCard((AgentUiEasingNode)node, context.InvokeAction);
}

internal sealed class AgentOptionGalleryNodeRenderer : IAgentUiNodeRenderer
{
    public bool CanRender(AgentUiNode node) => node is AgentUiOptionGalleryNode;

    public Control Render(AgentUiNode node, AgentUiRenderContext context)
        => new AgentOptionGalleryCard((AgentUiOptionGalleryNode)node, context.Services);
}

internal sealed class AgentCompareNodeRenderer : IAgentUiNodeRenderer
{
    public bool CanRender(AgentUiNode node) => node is AgentUiCompareNode;

    public Control Render(AgentUiNode node, AgentUiRenderContext context)
        => new AgentCompareCard((AgentUiCompareNode)node, context.Services);
}

internal sealed class AgentPropertyEditorNodeRenderer : IAgentUiNodeRenderer
{
    public bool CanRender(AgentUiNode node) => node is AgentUiPropertyEditorNode;

    public Control Render(AgentUiNode node, AgentUiRenderContext context)
        => new AgentPropertyEditorCard((AgentUiPropertyEditorNode)node, context.InvokeAction);
}

internal sealed class BuiltInAgentUiNodeRenderer : IAgentUiNodeRenderer
{
    public bool CanRender(AgentUiNode node) => node is
        AgentUiStackNode or AgentUiTextNode or AgentUiMetricListNode or
        AgentUiCalloutNode or AgentUiActionListNode or AgentUiDividerNode;

    public Control Render(AgentUiNode node, AgentUiRenderContext context) => node switch
    {
        AgentUiStackNode stack => RenderStack(stack, context),
        AgentUiTextNode text => RenderText(text),
        AgentUiMetricListNode metrics => RenderMetrics(metrics),
        AgentUiCalloutNode callout => RenderCallout(callout),
        AgentUiActionListNode list => RenderActionList(list, context),
        AgentUiDividerNode => RenderDivider(),
        _ => new Panel()
    };

    internal static Button CreateActionButton(AgentUiAction action, Action<AgentUiAction, Control> invokeAction, bool compact = false)
    {
        var button = new Button
        {
            Padding = compact ? new Thickness(8, 3) : new Thickness(10, 5),
            MinHeight = compact ? 26 : 30,
            Content = CreateActionContent(action),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (action.Primary)
            button.Classes.Add("accent");
        AutomationProperties.SetName(button, action.Label);
        button.Click += (_, _) => invokeAction(action, button);
        return button;
    }

    private static Control CreateActionContent(AgentUiAction action)
    {
        Icon icon = action switch
        {
            AgentUiNavigateAction => Icon.ArrowForward,
            AgentUiCopyAction => Icon.Copy,
            _ => Icon.Send
        };
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Children =
            {
                new FluentIcon { Icon = icon, FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = action.Label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
            }
        };
    }

    private static Control RenderStack(AgentUiStackNode stack, AgentUiRenderContext context)
    {
        if (stack.Orientation == AgentUiOrientation.Horizontal)
        {
            var wrap = new WrapPanel
            {
                ItemSpacing = stack.Spacing,
                LineSpacing = stack.Spacing
            };
            foreach (var child in stack.Children)
                wrap.Children.Add(context.RenderChild(child));
            return wrap;
        }

        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = stack.Spacing
        };
        foreach (var child in stack.Children)
            panel.Children.Add(context.RenderChild(child));
        return panel;
    }

    private static Control RenderText(AgentUiTextNode text)
    {
        var block = new SelectableTextBlock
        {
            Text = text.Text,
            TextWrapping = TextWrapping.Wrap
        };
        switch (text.Tone)
        {
            case AgentUiTextTone.Heading:
                block.FontSize = 13.5;
                block.FontWeight = FontWeight.SemiBold;
                break;
            case AgentUiTextTone.Secondary:
                block.Classes.Add("agent-secondary");
                break;
            case AgentUiTextTone.Caption:
                block.Classes.Add("agent-caption");
                break;
            default:
                block.FontSize = 13;
                break;
        }
        return block;
    }

    private static Control RenderMetrics(AgentUiMetricListNode metrics)
    {
        var panel = new WrapPanel
        {
            ItemSpacing = 6,
            LineSpacing = 6
        };

        foreach (var item in metrics.Items)
        {
            var content = new StackPanel { Spacing = 1 };
            content.Children.Add(new TextBlock
            {
                Text = item.Label,
                Classes = { "agent-caption" },
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            content.Children.Add(new SelectableTextBlock
            {
                Text = item.Value,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrWhiteSpace(item.Detail))
            {
                content.Children.Add(new TextBlock
                {
                    Text = item.Detail,
                    Classes = { "agent-caption" },
                    TextWrapping = TextWrapping.Wrap
                });
            }

            var tile = new Border
            {
                MinWidth = 104,
                Padding = new Thickness(9, 6),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Child = content
            };
            tile.Bind(Border.BackgroundProperty, tile.GetResourceObservable("ControlAltFillColorSecondaryBrush"));
            tile.Bind(Border.BorderBrushProperty, tile.GetResourceObservable("DividerStrokeColorDefaultBrush"));
            panel.Children.Add(tile);
        }

        return panel;
    }

    private static Control RenderCallout(AgentUiCalloutNode callout)
    {
        (Icon icon, string backgroundKey) = callout.Severity switch
        {
            AgentUiSeverity.Success => (Icon.CheckmarkCircle, "SystemFillColorSuccessBackgroundBrush"),
            AgentUiSeverity.Warning => (Icon.Warning, "SystemFillColorCautionBackgroundBrush"),
            AgentUiSeverity.Error => (Icon.ErrorCircle, "SystemFillColorCriticalBackgroundBrush"),
            _ => (Icon.Info, "ControlAltFillColorSecondaryBrush")
        };

        var textStack = new StackPanel { Spacing = 2 };
        if (!string.IsNullOrWhiteSpace(callout.Title))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = callout.Title,
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
        }
        textStack.Children.Add(new SelectableTextBlock
        {
            Text = callout.Message,
            Classes = { "agent-secondary" },
            TextWrapping = TextWrapping.Wrap
        });

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8
        };
        var iconControl = new FluentIcon
        {
            Icon = icon,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0)
        };
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(iconControl);
        grid.Children.Add(textStack);

        var border = new Border
        {
            Padding = new Thickness(9, 7),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = grid
        };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable(backgroundKey));
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("DividerStrokeColorDefaultBrush"));
        return border;
    }

    private static Control RenderActionList(AgentUiActionListNode list, AgentUiRenderContext context)
    {
        var stack = new StackPanel { Spacing = 4 };
        foreach (var item in list.Items)
        {
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                ColumnSpacing = 8
            };

            var info = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center
            };
            info.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrWhiteSpace(item.Detail))
            {
                info.Children.Add(new TextBlock
                {
                    Text = item.Detail,
                    Classes = { "agent-caption" },
                    TextWrapping = TextWrapping.Wrap
                });
            }
            grid.Children.Add(info);

            if (!string.IsNullOrWhiteSpace(item.Badge))
            {
                var badge = new Border
                {
                    Padding = new Thickness(6, 2),
                    CornerRadius = new CornerRadius(4),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = item.Badge,
                        Classes = { "agent-caption" }
                    }
                };
                badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("SubtleFillColorSecondaryBrush"));
                Grid.SetColumn(badge, 1);
                grid.Children.Add(badge);
            }

            if (item.Action is { } action)
            {
                var button = CreateActionButton(action, context.InvokeAction, compact: true);
                button.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(button, 2);
                grid.Children.Add(button);
            }

            var row = new Border
            {
                Padding = new Thickness(8, 6),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Child = grid
            };
            row.Bind(Border.BackgroundProperty, row.GetResourceObservable("ControlAltFillColorSecondaryBrush"));
            row.Bind(Border.BorderBrushProperty, row.GetResourceObservable("DividerStrokeColorDefaultBrush"));
            stack.Children.Add(row);
        }

        return stack;
    }

    private static Control RenderDivider()
    {
        var divider = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 2)
        };
        divider.Bind(Border.BackgroundProperty, divider.GetResourceObservable("DividerStrokeColorDefaultBrush"));
        return divider;
    }
}

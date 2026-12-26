using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Editor.Components.AgentTab.Views;

// Submits or skips a form: result is what the card keeps and prompt the message the agent gets. Returns false when it
// was refused, such as while the composer holds a draft.
internal delegate Task<bool> AgentUiCompleteForm(AgentUiFormResult result, string label, string prompt);

// What node views get from the card they are on besides running plain actions: the options applied on it, where
// relative image paths resolve, how to apply an option, and for a form how to finish it and the frame rate it reads
// timecodes at.
internal sealed class AgentUiSurfaceServices(
    AgentUiSurfaceChoices choices,
    string? projectDirectory,
    Func<AgentUiOption, Task<bool>> applyOption,
    AgentUiCompleteForm completeForm,
    Func<Rational> frameRate,
    string? surfaceTitle
)
{
    public AgentUiSurfaceChoices Choices { get; } = choices;
    public string? ProjectDirectory { get; } = projectDirectory;
    public string? SurfaceTitle { get; } = surfaceTitle;
    public Rational FrameRate => frameRate();

    public Task<bool> ApplyOptionAsync(AgentUiOption option) => applyOption(option);

    public Task<bool> CompleteFormAsync(AgentUiFormResult result, string label, string prompt) =>
        completeForm(result, label, prompt);
}

// The node kinds are the closed set AgentUiNode declares, so a switch picks the view of each.
internal static class AgentUiNodeRenderer
{
    public static Control Render(
        AgentUiNode node,
        Action<AgentUiAction, Control> invokeAction,
        AgentUiSurfaceServices services
    ) => Render(node, new RenderContext(invokeAction, services));

    private static Control Render(AgentUiNode node, RenderContext context) =>
        node switch
        {
            AgentUiStackNode stack => RenderStack(stack, context),
            AgentUiTextNode text => RenderText(text),
            AgentUiMetricListNode metrics => RenderMetrics(metrics),
            AgentUiCalloutNode callout => RenderCallout(callout),
            AgentUiActionListNode list => RenderActionList(list, context),
            AgentUiDividerNode => RenderDivider(),
            AgentUiPropertyEditorNode editor => new AgentPropertyEditorCard(editor, context.InvokeAction),
            AgentUiOptionGalleryNode gallery => new AgentOptionGalleryCard(gallery, context.Services),
            AgentUiCompareNode compare => new AgentCompareCard(compare, context.Services),
            AgentUiEasingNode easing => new AgentEasingCard(easing, context.InvokeAction),
            AgentUiFormNode form => new AgentFormCard(form, context.Services),
            AgentUiToolNode tool => new AgentEmbeddedToolCard(tool, context.InvokeAction),
            _ => new TextBlock
            {
                Text = node.GetType().Name,
                Classes = { "agent-caption" },
                TextWrapping = TextWrapping.Wrap,
            },
        };

    private sealed record RenderContext(Action<AgentUiAction, Control> InvokeAction, AgentUiSurfaceServices Services);

    // A primary action is filled with the accent; the others stay transparent until hovered, so a card keeps one fill. A
    // secondary jump or copy is its icon alone, with its label as the tooltip; a prompt keeps its words, which say what it
    // asks for.
    internal static Button CreateActionButton(AgentUiAction action, Action<AgentUiAction, Control> invokeAction)
    {
        Icon icon = action switch
        {
            AgentUiNavigateAction => Icon.ArrowForward,
            AgentUiCopyAction => Icon.Copy,
            _ => Icon.Send,
        };
        Button button =
            !action.Primary && action is AgentUiNavigateAction or AgentUiCopyAction
                ? AgentCardChrome.IconButton(null, icon, action.Label)
                : AgentCardChrome.TextButton(null, icon, action.Label, action.Primary);
        button.Click += (_, _) => invokeAction(action, button);
        return button;
    }

    private static Control RenderStack(AgentUiStackNode stack, RenderContext context)
    {
        if (stack.Orientation == AgentUiOrientation.Horizontal)
        {
            var wrap = new WrapPanel { ItemSpacing = stack.Spacing, LineSpacing = stack.Spacing };
            foreach (var child in stack.Children)
                wrap.Children.Add(Render(child, context));
            return wrap;
        }

        var panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = stack.Spacing };
        foreach (var child in stack.Children)
            panel.Children.Add(Render(child, context));
        return panel;
    }

    private static Control RenderText(AgentUiTextNode text)
    {
        var block = new SelectableTextBlock { Text = text.Text, TextWrapping = TextWrapping.Wrap };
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

    // Columns of one width, as many to a row as fit, set apart by space alone.
    private static Control RenderMetrics(AgentUiMetricListNode metrics)
    {
        var panel = new AgentUiColumnsPanel
        {
            MinColumnWidth = 116,
            MaxColumns = 4,
            Spacing = AgentCardChrome.GridGutter,
        };

        foreach (var item in metrics.Items)
        {
            var content = new StackPanel { Spacing = 1 };
            content.Children.Add(AgentCardChrome.Line(item.Label, className: "agent-caption"));
            content.Children.Add(
                new SelectableTextBlock
                {
                    Text = item.Value,
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                }
            );
            if (!string.IsNullOrWhiteSpace(item.Detail))
                content.Children.Add(AgentCardChrome.Line(item.Detail, className: "agent-caption"));

            panel.Children.Add(content);
        }

        return panel;
    }

    private static Control RenderCallout(AgentUiCalloutNode callout)
    {
        (Icon icon, string? backgroundKey) = callout.Severity switch
        {
            AgentUiSeverity.Success => (Icon.CheckmarkCircle, "SystemFillColorSuccessBackgroundBrush"),
            AgentUiSeverity.Warning => (Icon.Warning, "SystemFillColorCautionBackgroundBrush"),
            AgentUiSeverity.Error => (Icon.ErrorCircle, "SystemFillColorCriticalBackgroundBrush"),
            _ => (Icon.Info, null),
        };

        var textStack = new StackPanel { Spacing = 2 };
        if (!string.IsNullOrWhiteSpace(callout.Title))
        {
            textStack.Children.Add(
                new TextBlock
                {
                    Text = callout.Title,
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        }
        textStack.Children.Add(
            new SelectableTextBlock
            {
                Text = callout.Message,
                Classes = { "agent-secondary" },
                TextWrapping = TextWrapping.Wrap,
            }
        );

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        var iconControl = new FluentIcon
        {
            Icon = icon,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
        };
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(iconControl);
        grid.Children.Add(textStack);

        // A severity is a soft tint with no frame; an info callout is plain text beside its icon.
        if (backgroundKey is null)
            return grid;
        var border = new Border
        {
            Padding = new Thickness(9, 7),
            CornerRadius = new CornerRadius(6),
            Child = grid,
        };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable(backgroundKey));
        return border;
    }

    // Rows split by dividers, each with its own action at the end.
    private static Control RenderActionList(AgentUiActionListNode list, RenderContext context)
    {
        var rows = new List<Control>();
        foreach (var item in list.Items)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };

            var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(
                new TextBlock
                {
                    Text = item.Title,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                }
            );
            if (!string.IsNullOrWhiteSpace(item.Detail))
                info.Children.Add(AgentCardChrome.Line(item.Detail, className: "agent-caption"));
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
                        Classes = { "agent-caption" },
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = 96,
                    },
                };
                badge.Bind(Border.BackgroundProperty, badge.GetResourceObservable("SubtleFillColorSecondaryBrush"));
                ToolTip.SetTip(badge, item.Badge);
                Grid.SetColumn(badge, 1);
                grid.Children.Add(badge);
            }

            if (item.Action is { } action)
            {
                var button = CreateActionButton(action, context.InvokeAction);
                button.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(button, 2);
                grid.Children.Add(button);
            }

            rows.Add(grid);
        }

        return AgentCardChrome.DividedList(rows);
    }

    private static Control RenderDivider()
    {
        Border divider = AgentCardChrome.Divider();
        divider.Margin = new Thickness(0, 2);
        return divider;
    }
}

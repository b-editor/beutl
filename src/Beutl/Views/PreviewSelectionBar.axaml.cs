using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;

namespace Beutl.Views;

// Floats beside what is selected in the preview, with what is often done with it.
internal sealed partial class PreviewSelectionBar : UserControl
{
    // The frame, with a mark in its middle.
    public static readonly Geometry CenterIcon = Geometry.Parse(
        "F0 M3.5,2 H12.5 A2.5,2.5 0 0 1 15,4.5 V11.5 A2.5,2.5 0 0 1 12.5,14 H3.5 A2.5,2.5 0 0 1 1,11.5 V4.5 A2.5,2.5 0 0 1 3.5,2 Z "
        + "M3.5,3 H12.5 A1.5,1.5 0 0 1 14,4.5 V11.5 A1.5,1.5 0 0 1 12.5,13 H3.5 A1.5,1.5 0 0 1 2,11.5 V4.5 A1.5,1.5 0 0 1 3.5,3 Z "
        + "M7.5,5.5 A0.5,0.5 0 0 1 8.5,5.5 V7.5 H10.5 A0.5,0.5 0 0 1 10.5,8.5 H8.5 V10.5 A0.5,0.5 0 0 1 7.5,10.5 V8.5 H5.5 A0.5,0.5 0 0 1 5.5,7.5 H7.5 Z");

    public PreviewSelectionBar()
    {
        InitializeComponent();
    }

    // The control is the button, for what opens at it.
    public event Action<PreviewAction, Control>? ActionRequested;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        foreach (Button button in this.GetLogicalDescendants().OfType<Button>())
        {
            var action = (PreviewAction)button.Tag!;
            string name = GetName(action);
            AutomationProperties.SetName(button, name);
            ToolTip.SetTip(button, GetGesture(action) is { } gesture ? $"{name} ({gesture.ToString("p", null)})" : name);
        }
    }

    internal static string GetName(PreviewAction action) => action switch
    {
        PreviewAction.EditText => Strings.EditText,
        PreviewAction.Fill => GraphicsStrings.Fill,
        PreviewAction.EditPath => Strings.EditPath,
        PreviewAction.Fit => GraphicsStrings.FrameFit,
        PreviewAction.Replace => MissingMediaStrings.ReplaceAction,
        PreviewAction.FlipHorizontally => Strings.FlipHorizontally,
        PreviewAction.Center => Strings.CenterInFrame,
        PreviewAction.Group => Strings.Group_Make,
        PreviewAction.Duplicate => Strings.Duplicate,
        PreviewAction.Delete => Strings.Delete,
        PreviewAction.More => Strings.MoreActions,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    // For the menu, where the fill has no swatch.
    internal static FAIconSource GetIcon(PreviewAction action) => action switch
    {
        PreviewAction.EditText => Fluent(Icon.TextEditStyle),
        PreviewAction.Fill => Fluent(Icon.Color),
        PreviewAction.EditPath => Fluent(Icon.BezierCurveSquare),
        PreviewAction.Fit => Fluent(Icon.PageFit),
        PreviewAction.Replace => Fluent(Icon.ArrowSwap),
        PreviewAction.FlipHorizontally => Fluent(Icon.FlipHorizontal),
        PreviewAction.Center => new FAPathIconSource { Data = CenterIcon },
        PreviewAction.Group => Fluent(Icon.Group),
        PreviewAction.Duplicate => Fluent(Icon.Copy),
        PreviewAction.Delete => Fluent(Icon.Delete),
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
    };

    private static FluentIconSource Fluent(Icon icon) => new() { Icon = icon };

    internal static KeyGesture? GetGesture(PreviewAction action)
        => GetCommand(action) is { } command ? GetCommandGestureExtension.GetKeyGesture(typeof(TimelineTabExtension), command) : null;

    // What the pressed keys are for.
    internal static PreviewAction? FindAction(KeyEventArgs e)
        => Enum.GetValues<PreviewAction>().Select(action => (PreviewAction?)action).FirstOrDefault(action =>
            GetCommand(action!.Value) is { } command
            && AppHelper.GetContextCommandManager?.Invoke()?.GetDefinitions<TimelineTabExtension>().FirstOrDefault(entry => entry.Definition.Id == command)
                is { } entry
            // A command can be without keys.
            && ContextCommandManager.CurrentGestures(entry).Any(gesture => gesture?.Matches(e) == true));

    // The timeline does the same for what is selected in it, with keys that can be changed.
    private static string? GetCommand(PreviewAction action) => action switch
    {
        PreviewAction.Group => "timeline.group",
        PreviewAction.Duplicate => "timeline.duplicate",
        PreviewAction.Delete => "timeline.delete",
        _ => null,
    };

    private void OnActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PreviewAction action } button) ActionRequested?.Invoke(action, button);
    }
}

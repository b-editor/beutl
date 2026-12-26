using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Xaml.Interactivity;
using Beutl.Animation;
using Beutl.Controls.Behaviors;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

// What an inline header shows, from the handle alone to every control.
public enum InlineAnimationLayerHeaderLayout
{
    HandleOnly,
    Name,
    CloseOnly,
    Compact,
    Full,
}

public partial class InlineAnimationLayerHeader : UserControl
{
    // The narrowest inline header that fits each layout: the 14 px indent, the 14 px handle, the 22 px Close
    // button, the 30 px Open button, and the name. Full, Compact and CloseOnly leave 80 px for the name, as the
    // layer header above leaves at full width; Name leaves 66 px, the same as the layer header's narrowest name.
    internal const double NameMinWidth = 80;
    internal const double CloseOnlyMinWidth = 116;
    internal const double CompactMinWidth = 146;
    internal const double FullMinWidth = 160;

    private readonly FlyoutBase? _handleMenu;

    public InlineAnimationLayerHeader()
    {
        InitializeComponent();
        _handleMenu = border.ContextFlyout;
        border.ContextFlyout = null;
        Interaction.GetBehaviors(this).Add(new _DragBehavior() { DragControl = border });
    }

    internal InlineAnimationLayerHeaderLayout HeaderLayout { get; private set; } =
        InlineAnimationLayerHeaderLayout.Full;

    internal static InlineAnimationLayerHeaderLayout GetLayout(double width) =>
        width switch
        {
            >= FullMinWidth => InlineAnimationLayerHeaderLayout.Full,
            >= CompactMinWidth => InlineAnimationLayerHeaderLayout.Compact,
            >= CloseOnlyMinWidth => InlineAnimationLayerHeaderLayout.CloseOnly,
            >= NameMinWidth => InlineAnimationLayerHeaderLayout.Name,
            _ => InlineAnimationLayerHeaderLayout.HandleOnly,
        };

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyLayout(GetLayout(e.NewSize.Width));
    }

    // The indent goes first, then Open, then Close, then the name; the handle stays and its menu offers what is
    // hidden. Compact hides only the indent, which no menu item stands for, so the handle has no menu there.
    private void ApplyLayout(InlineAnimationLayerHeaderLayout layout)
    {
        if (HeaderLayout == layout)
            return;

        HeaderLayout = layout;
        RootGrid.ColumnDefinitions[0].Width =
            layout == InlineAnimationLayerHeaderLayout.Full ? new GridLength(14) : new GridLength(0);
        NameTextBox.IsVisible = layout >= InlineAnimationLayerHeaderLayout.Name;
        CloseButton.IsVisible = layout >= InlineAnimationLayerHeaderLayout.CloseOnly;
        OpenButton.IsVisible = layout >= InlineAnimationLayerHeaderLayout.Compact;
        border.ContextFlyout = layout <= InlineAnimationLayerHeaderLayout.CloseOnly ? _handleMenu : null;
    }

    private void HandleMenu_Opening(object? sender, EventArgs e)
    {
        CloseMenuItem.IsVisible = !CloseButton.IsVisible;
        OpenMenuItem.IsVisible = !OpenButton.IsVisible;
    }

    private void OpenTab_Click(object? sender, RoutedEventArgs e)
    {
        if (
            DataContext is InlineAnimationLayerViewModel viewModel
            && viewModel.Property is IAnimatablePropertyAdapter { Animation: IKeyFrameAnimation kfAnimation }
        )
        {
            var editorContext = viewModel.Timeline.EditorContext;
            GraphEditorTabViewModel graphEditorViewModel = GraphEditorTabViewModel.FindReusable(
                editorContext,
                viewModel.Element.Model,
                kfAnimation
            ) ?? new GraphEditorTabViewModel(editorContext);
            graphEditorViewModel.Element.Value = viewModel.Element.Model;
            graphEditorViewModel.Select(kfAnimation);
            editorContext.OpenToolTab(graphEditorViewModel);
        }
    }

    private sealed class _DragBehavior : GenericDragBehavior
    {
        protected override void OnMoveDraggedItem(ItemsControl? itemsControl, int oldIndex, int newIndex)
        {
            if (
                AssociatedObject?.DataContext is InlineAnimationLayerViewModel viewModel
                && viewModel.LayerHeader.Value is { } layerHeader
            )
            {
                layerHeader.Inlines.Move(oldIndex, newIndex);
            }
        }
    }
}

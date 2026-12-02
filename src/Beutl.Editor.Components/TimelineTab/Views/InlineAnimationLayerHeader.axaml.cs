using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Xaml.Interactivity;

using Beutl.Animation;
using Beutl.Controls.Behaviors;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.ViewModels;

namespace Beutl.Editor.Components.TimelineTab.Views;

// What an inline animation header shows, from the handle alone to every control.
public enum InlineAnimationLayerHeaderLayout
{
    HandleOnly,
    Name,
    Full,
}

public partial class InlineAnimationLayerHeader : UserControl
{
    internal const double IndentWidth = 14;
    internal const double NameMinWidth = LayerHeader.NameMinWidth;
    internal const double FullMinWidth = 146;

    private readonly FlyoutBase? _handleMenu;

    public InlineAnimationLayerHeader()
    {
        InitializeComponent();
        _handleMenu = border.ContextFlyout;
        border.ContextFlyout = null;
        Interaction.GetBehaviors(this).Add(new _DragBehavior()
        {
            DragControl = border
        });
    }

    internal InlineAnimationLayerHeaderLayout HeaderLayout { get; private set; } = InlineAnimationLayerHeaderLayout.Full;

    internal static InlineAnimationLayerHeaderLayout GetLayout(double width) => width switch
    {
        >= FullMinWidth => InlineAnimationLayerHeaderLayout.Full,
        >= NameMinWidth => InlineAnimationLayerHeaderLayout.Name,
        _ => InlineAnimationLayerHeaderLayout.HandleOnly,
    };

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyLayout(GetLayout(e.NewSize.Width));
    }

    // Buttons go first, then the name and indent; the handle's right-click menu offers Close and Open in tab.
    private void ApplyLayout(InlineAnimationLayerHeaderLayout layout)
    {
        if (HeaderLayout == layout) return;

        HeaderLayout = layout;
        RootGrid.ColumnDefinitions[0].Width = new GridLength(layout == InlineAnimationLayerHeaderLayout.HandleOnly ? 0 : IndentWidth);
        NameTextBox.IsVisible = layout >= InlineAnimationLayerHeaderLayout.Name;
        bool showButtons = layout == InlineAnimationLayerHeaderLayout.Full;
        CloseButton.IsVisible = showButtons;
        OpenTabButton.IsVisible = showButtons;
        border.ContextFlyout = showButtons ? null : _handleMenu;
    }

    private void HandleMenu_Opening(object? sender, EventArgs e)
    {
        OpenTabMenuItem.IsVisible = !OpenTabButton.IsVisible;
        CloseMenuItem.IsVisible = !CloseButton.IsVisible;
    }

    private void OpenTab_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is InlineAnimationLayerViewModel viewModel
            && viewModel.Property is IAnimatablePropertyAdapter { Animation: IKeyFrameAnimation kfAnimation })
        {
            var editorContext = viewModel.Timeline.EditorContext;
            GraphEditorTabViewModel graphEditorViewModel =
                GraphEditorTabViewModel.FindReusable(editorContext, viewModel.Element.Model, kfAnimation)
                ?? new GraphEditorTabViewModel(editorContext);
            graphEditorViewModel.Element.Value = viewModel.Element.Model;
            graphEditorViewModel.Select(kfAnimation);
            editorContext.OpenToolTab(graphEditorViewModel);
        }
    }

    private sealed class _DragBehavior : GenericDragBehavior
    {
        protected override void OnMoveDraggedItem(ItemsControl? itemsControl, int oldIndex, int newIndex)
        {
            if (AssociatedObject?.DataContext is InlineAnimationLayerViewModel viewModel
                && viewModel.LayerHeader.Value is { } layerHeader)
            {
                layerHeader.Inlines.Move(oldIndex, newIndex);
            }
        }
    }
}

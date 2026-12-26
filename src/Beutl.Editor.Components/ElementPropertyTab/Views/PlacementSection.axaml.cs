using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

// The section of the element panel that says where an object is.
internal sealed partial class PlacementSection : UserControl
{
    // Of five icons, the most there are on one side.
    private const double IconsWidth = 149;

    private readonly OwnObjectRow _ownRow;
    private FAMenuFlyout? _transforms;

    public PlacementSection()
    {
        InitializeComponent();
        _ownRow = new OwnObjectRow(ownRow);
        PropertyFieldsPanel.SetSharedRow(iconsX, new SharedRowField(null, IconsWidth));
        PropertyFieldsPanel.SetSharedRow(iconsY, new SharedRowField(null, IconsWidth));

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private TransformEditorViewModel? Transform =>
        (DataContext as PlacementSectionViewModel)?.Transform is { IsDisposed: false } transform ? transform : null;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        var viewModel = DataContext as PlacementSectionViewModel;
        _ownRow.Follow(viewModel?.Transform);
        ShowIcons(alignmentX, viewModel?.AlignmentX);
        ShowIcons(alignmentY, viewModel?.AlignmentY);
    }

    // A group has no alignment, which must leave no gap.
    private static void ShowIcons(ContentControl place, IPropertyEditorContext? context)
    {
        place.Content = CreateIcons(context);
        place.IsVisible = place.Content is not null;
    }

    // The choices of an editor as icons, without the box of a field.
    private static Control? CreateIcons(IPropertyEditorContext? context)
    {
        if (
            context is null
            || !PropertyEditorHost.TryCreateControl(context, PropertyEditorSurface.Field, out Control? control)
        )
        {
            return null;
        }

        control.DataContext = context;
        if ((control as PropertyLinkRow)?.Editor is { } editor)
            editor.Classes.Add("icons-only");
        else
            control.Classes.Add("icons-only");
        return control;
    }

    private void AddClick(object? sender, RoutedEventArgs e)
    {
        _transforms ??= new FAMenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            ItemsSource = TransformEditor.CreateMenuItems(type => Transform?.AddItem(type)),
        };
        _transforms.ShowAt(addButton);
    }

    private void ClearClick(object? sender, RoutedEventArgs e) => Transform?.SetNull();

    private void FlipHorizontallyClick(object? sender, RoutedEventArgs e) =>
        (DataContext as PlacementSectionViewModel)?.FlipHorizontally();

    private void FlipVerticallyClick(object? sender, RoutedEventArgs e) =>
        (DataContext as PlacementSectionViewModel)?.FlipVertically();

    private void OnDragOver(object? sender, DragEventArgs e) =>
        EditorDragDropHelper.HandleEditorDragOver(e, BeutlDataFormats.Transform);

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (Transform is { } transform)
            EditorDragDropHelper.HandleEditorDrop(e, transform);
    }
}

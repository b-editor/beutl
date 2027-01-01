using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.SubjectFraming;
using Beutl.Graphics.Transformation;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

// Says where an object is, in the section that the element panel has for it or among the fields of what has a transform as well.
internal sealed partial class PlacementSection : UserControl
{
    // Of five icons, the most there are on one side.
    private const double IconsWidth = 149;

    private readonly TransformReorder _reorder;
    private readonly FitSubjectButton _fitSubjectButton = new();
    private FAMenuFlyout? _transforms;
    // The one that the menu was opened for.
    private Transform? _menuTransform;

    public PlacementSection()
    {
        InitializeComponent();
        ((Panel)icons.Parent!).Children.Remove(icons);
        items.ItemTemplate = new FuncDataTemplate<object>((item, _) => CreateItem(item));
        _reorder = new TransformReorder(this, items, overlay);
        PropertyFieldsPanel.SetSharedRow(iconsX, new SharedRowField(null, IconsWidth));
        PropertyFieldsPanel.SetSharedRow(iconsY, new SharedRowField(null, IconsWidth));
        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(titleButtons, (FAMenuFlyout)ContextFlyout!);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private TransformEditorViewModel? Transform
        => (DataContext as PlacementSectionViewModel)?.Transform is { IsDisposed: false } transform ? transform : null;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        var viewModel = DataContext as PlacementSectionViewModel;
        _fitSubjectButton.DataContext = viewModel?.FitSubject;
        if (viewModel is not null) PlaceButtons(viewModel.Title is not null);
        _reorder.Cancel();
        ShowIcons(alignmentX, viewModel?.AlignmentX);
        ShowIcons(alignmentY, viewModel?.AlignmentY);
        // Without those of an alignment the icons are few enough for one row at any width.
        icons.SharesNarrowRows = viewModel is { AlignmentX: null, AlignmentY: null };
    }

    private Control? CreateItem(object? item)
    {
        switch (item)
        {
            case PlacementSectionViewModel:
                if (icons.Parent is Decorator place) place.Child = null;
                return new Decorator { Child = icons };
            case ListItemEditorViewModel<Transform> row:
                return CreateRow(row.Context, () => (DataContext as PlacementSectionViewModel)?.Delete(row), row.IsShown);
            // The one that the object holds itself while that is no group, as older projects have it.
            case TransformEditorViewModel own:
                return CreateRow(own, own.SetNull, Observable.Return(true));
            case IPropertyEditorContext context:
                return CreateField(context);
            default:
                return null;
        }
    }

    private static ObjectRow CreateRow(IPropertyEditorContext? context, Action delete, IObservable<bool> isShown)
    {
        var row = new ObjectRow { DataContext = context };
        row.DeleteRequested += (_, _) => delete();
        row[!IsVisibleProperty] = isShown.ToBinding();
        return row;
    }

    // Right below how the picture is fitted into the frame is what the frame shows of it.
    private Control? CreateField(IPropertyEditorContext context)
    {
        Control? field = PropertyEditorContextToViewConverter.Field.Build(context);
        if (field is null || context is not FrameFitEditorViewModel) return field;

        (_fitSubjectButton.Parent as Panel)?.Children.Remove(_fitSubjectButton);
        return new StackPanel { Spacing = PropertyFieldsPanel.Gap, Children = { field, _fitSubjectButton } };
    }

    // Without a title its buttons come first among the icons.
    private void PlaceButtons(bool hasTitle)
    {
        header.IsVisible = hasTitle;
        Panel place = hasTitle ? header : iconsX;
        if (titleButtons.Parent != place)
        {
            (titleButtons.Parent as Panel)?.Children.Remove(titleButtons);
            place.Children.Insert(hasTitle ? place.Children.Count : 0, titleButtons);
        }

        foreach (Control button in titleButtons.Children)
        {
            DockPanel.SetDock(button, hasTitle ? Dock.Right : Dock.Left);
            button.Margin = hasTitle ? new Thickness(0, 0, 4, 0) : new Thickness(4, 0, 0, 0);
        }
    }

    // A group has no alignment, which must leave no gap.
    private static void ShowIcons(ContentControl place, IPropertyEditorContext? context)
    {
        place.Content = FieldLayout.CreateIcons(context);
        place.IsVisible = place.Content is not null;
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

    private void MenuOpening(object? sender, EventArgs e)
    {
        _menuTransform = _reorder.Pointed;
        bool isOfTransform = _menuTransform is not null;
        visibleItem.IsVisible = deleteItem.IsVisible = transformSeparator.IsVisible = isOfTransform;
        // One that is off has a row, and no grip.
        visibleItem.IsChecked = isOfTransform;
    }

    private void TurnOffClick(object? sender, RoutedEventArgs e)
    {
        if (_menuTransform is { } transform) (DataContext as PlacementSectionViewModel)?.TurnOff(transform);
    }

    private void DeleteClick(object? sender, RoutedEventArgs e)
    {
        if (_menuTransform is { } transform) (DataContext as PlacementSectionViewModel)?.Delete(transform);
    }

    private void ClearClick(object? sender, RoutedEventArgs e) => Transform?.SetNull();

    private void FlipHorizontallyClick(object? sender, RoutedEventArgs e)
        => (DataContext as PlacementSectionViewModel)?.FlipHorizontally();

    private void FlipVerticallyClick(object? sender, RoutedEventArgs e)
        => (DataContext as PlacementSectionViewModel)?.FlipVertically();

    private void OnDragOver(object? sender, DragEventArgs e)
        => EditorDragDropHelper.HandleEditorDragOver(e, BeutlDataFormats.Transform);

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (Transform is { } transform)
            EditorDragDropHelper.HandleEditorDrop(e, transform);
    }
}

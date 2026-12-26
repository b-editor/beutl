using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// A section of the element panel for a property that holds objects of one kind, such as effects: its title, the button that
// adds one, and a row for each.
public sealed partial class ObjectListSection : UserControl
{
    private readonly OwnObjectRow _ownRow;

    public ObjectListSection()
    {
        InitializeComponent();
        _ownRow = new OwnObjectRow(ownRow);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);

        EditorMenuHelper.AttachRepairMenus(this, (FAMenuFlyout)header.ContextFlyout!, () =>
            ViewModel is { NeedsRepair: true }
        );
    }

    [GeneratedStyledProperty]
    public partial string? Title { get; set; }

    private IObjectListEditorViewModel? ViewModel =>
        DataContext is IObjectListEditorViewModel { IsDisposed: false } viewModel ? viewModel : null;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _ownRow.Follow(ViewModel);
    }

    private async void AddClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
            await ObjectListPicker.AddAsync(this, sender as Control, viewModel);
    }

    private void ClearClick(object? sender, RoutedEventArgs e) => ViewModel?.SetNull();

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (ViewModel?.PasteFormat is { } format)
            EditorDragDropHelper.HandleEditorDragOver(e, format);
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is { } viewModel)
            EditorDragDropHelper.HandleEditorDrop(e, viewModel);
    }
}

// Shows the row of the object that a property holds itself while that is no group, as older projects have it.
internal sealed class OwnObjectRow(Panel host)
{
    private IDisposable? _subscription;

    public void Follow(IObjectListEditorViewModel? viewModel)
    {
        _subscription?.Dispose();
        host.Children.Clear();
        _subscription = viewModel?.HoldsOwnObject.Subscribe(holds =>
        {
            host.Children.Clear();
            if (!holds)
                return;

            var row = new ObjectRow { DataContext = viewModel };
            row.DeleteRequested += (_, _) => viewModel.SetNull();
            host.Children.Add(row);
        });
    }
}

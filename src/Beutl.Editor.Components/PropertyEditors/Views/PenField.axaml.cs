using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Media;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The stroke of a shape as a field of the element panel: how thick it is and its color. A click opens all of its settings,
// and gives a shape without a stroke one first.
public sealed partial class PenField : UserControl
{
    // Thick enough to be seen on a scene of the usual size.
    private const float NewThickness = 4;

    private Flyout? _settings;

    public PenField()
    {
        InitializeComponent();
        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, (FAMenuFlyout)((Border)Content!).ContextFlyout!);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) => EditorDragDropHelper.HandleTemplateFileDragOver(e));
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private PenEditorViewModel? ViewModel =>
        DataContext is PenEditorViewModel { IsDisposed: false } viewModel ? viewModel : null;

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _settings?.Hide();
        base.OnDetachedFromVisualTree(e);
    }

    private void OpenClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        if (viewModel.Value.Value is null)
        {
            viewModel.SetValue(
                null,
                new Pen
                {
                    Thickness = { Value = NewThickness },
                    Brush = { Value = new SolidColorBrush { Color = { Value = Colors.Black } } },
                }
            );
        }

        viewModel.IsExpanded.Value = true;
        viewModel.IsMinorExpanded.Value = true;
        _settings = (Flyout)Resources["Settings"]!;
        ((Control)_settings.Content!).DataContext = viewModel;
        SideWindow.Show(_settings, fieldButton);
    }

    private void SettingsClosed(object? sender, EventArgs e) => _settings = null;

    private void ResetClick(object? sender, RoutedEventArgs e) => ViewModel?.SetValue(ViewModel.Value.Value, new Pen());

    private void RemoveClick(object? sender, RoutedEventArgs e)
    {
        _settings?.Hide();
        ViewModel?.SetValue(ViewModel.Value.Value, null);
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is { } viewModel && EditorDragDropHelper.TryApplyDroppedTemplate(e, viewModel))
            e.Handled = true;
    }
}

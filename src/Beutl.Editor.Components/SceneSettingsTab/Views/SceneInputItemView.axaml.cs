using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Xaml.Interactivity;
using Beutl.Controls;
using Beutl.Controls.Behaviors;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;

namespace Beutl.Editor.Components.SceneSettingsTab.Views;

internal sealed partial class SceneInputItemView : UserControl
{
    private SceneInputItemViewModel? _viewModel;

    public SceneInputItemView()
    {
        InitializeComponent();
        Interaction.SetBehaviors(this,
        [
            new DragBehavior { DragControl = dragBorder },
        ]);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as SceneInputItemViewModel;
        if (_viewModel is not null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;

        RebuildEditor();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A null name stands for every property.
        if (e.PropertyName is null or nameof(SceneInputItemViewModel.Editor))
            RebuildEditor();
    }

    private void RebuildEditor()
    {
        editorHost.Children.Clear();
        if (_viewModel?.Editor is { } editor
            && PropertyEditorHost.TryCreateControl(editor, PropertyEditorSurface.Panel, out Control? control))
        {
            control.DataContext = editor;
            editorHost.Children.Add(control);
            editorHost.IsVisible = true;
            fallbackHost.IsVisible = false;
        }
        else
        {
            editorHost.IsVisible = false;
            fallbackHost.IsVisible = true;
        }
    }

    private void FallbackRename_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } viewModel) return;

        var flyout = new RenameFlyout { Text = viewModel.Name };
        flyout.Confirmed += (_, text) => viewModel.Rename(text);
        flyout.ShowAt(fallbackMenuButton);
    }

    private void FallbackDelete_Click(object? sender, RoutedEventArgs e)
        => _viewModel?.Delete();

    private sealed class DragBehavior : GenericDragBehavior
    {
        protected override void OnMoveDraggedItem(ItemsControl? itemsControl, int oldIndex, int newIndex)
        {
            if (itemsControl?.DataContext is SceneSettingsTabViewModel { Inputs: { } inputs })
                inputs.Move(oldIndex, newIndex);
        }
    }
}

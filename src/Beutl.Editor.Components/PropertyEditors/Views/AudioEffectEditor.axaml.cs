using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Services;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class AudioEffectEditor : UserControl
{
    private INotificationService Notifications => ControlNotifications.FromDataContextOrDefault(this);

    public AudioEffectEditor()
    {
        InitializeComponent();
        ExpandTransitionHelper.Attach(expandToggle, content);
        FallbackObjectViewHelper.Attach(this, view => content.Children.Add(view));

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);

        EditorMenuHelper.AttachRepairMenus(this, (FAMenuFlyout)expandToggle.ContextFlyout!, () =>
            DataContext is AudioEffectEditorViewModel { NeedsRepair: true }
        );
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not AudioEffectEditorViewModel { IsDisposed: false } viewModel)
            return;

        EditorDragDropHelper.HandleEditorDrop(e, viewModel);
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        EditorDragDropHelper.HandleEditorDragOver(e, BeutlDataFormats.AudioEffect);
    }

    private async void Tag_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AudioEffectEditorViewModel { IsDisposed: false } viewModel)
            await ObjectListPicker.AddAsync(this, sender as Control, viewModel);
    }

    private async void ChangeEffectTypeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AudioEffectEditorViewModel { IsDisposed: false } viewModel)
            return;

        object? result = await ObjectListPicker.PickAsync(this, null, viewModel);
        if (result is not null)
        {
            try
            {
                switch (result)
                {
                    case Type type:
                        viewModel.ChangeType(type);
                        break;
                    case SingleTypeLibraryItem item:
                        viewModel.ChangeType(item.ImplementationType, item.Id);
                        break;
                }
            }
            catch (Exception ex)
            {
                Notifications.ShowError(Strings.Error, ex.Message);
            }
        }
    }

    private void SetNullClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AudioEffectEditorViewModel { IsDisposed: false } viewModel)
        {
            viewModel.SetNull();
        }
    }
}

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Audio.Effects;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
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

        EditorMenuHelper.AttachRepairMenus(
            this,
            (FAMenuFlyout)expandToggle.ContextFlyout!,
            () => DataContext is AudioEffectEditorViewModel { NeedsRepair: true });
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not AudioEffectEditorViewModel { IsDisposed: false } viewModel) return;

        EditorDragDropHelper.HandleEditorDrop(e, viewModel, BeutlDataFormats.AudioEffect);
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        EditorDragDropHelper.HandleEditorDragOver(e, BeutlDataFormats.AudioEffect);
    }

    private async void Tag_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AudioEffectEditorViewModel { IsDisposed: false } viewModel) return;

        Type? type = await SelectType(sender as Control);
        if (type != null)
        {
            try
            {
                viewModel.AddItem(type);
            }
            catch (Exception ex)
            {
                Notifications.ShowError(Strings.Error, ex.Message);
            }
        }
    }

    private Task<Type?> SelectType(Control? button)
    {
        return PickerGuard.RunAsync(this, button, async () => await CoreObjectPickerHelper.ShowTypeOrReferenceAsync(
            this, DataContext, KnownLibraryItemFormats.AudioEffect, typeof(AudioEffect), captureThumbnails: false) as Type);
    }

    private async void ChangeEffectTypeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not AudioEffectEditorViewModel { IsDisposed: false } viewModel) return;

        Type? type = await SelectType(null);
        if (type != null)
        {
            try
            {
                viewModel.ChangeType(type);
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

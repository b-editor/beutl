using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Graphics.Effects;
using Beutl.Models;
using Beutl.Services;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class FilterEffectEditor : UserControl
{
    private INotificationService Notifications => ControlNotifications.FromDataContextOrDefault(this);

    public FilterEffectEditor()
    {
        InitializeComponent();
        ExpandTransitionHelper.Attach(expandToggle, content);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);

        FallbackObjectViewHelper.Attach(this, view => content.Children.Add(view));

        EditorMenuHelper.AttachRepairMenus(
            this,
            (FAMenuFlyout)expandToggle.ContextFlyout!,
            () => DataContext is FilterEffectEditorViewModel { NeedsRepair: true });
        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, (FAMenuFlyout)ReferenceMenuButton.Flyout!);
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not FilterEffectEditorViewModel { IsDisposed: false } viewModel) return;

        EditorDragDropHelper.HandleEditorDrop(e, viewModel, BeutlDataFormats.FilterEffect);
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        EditorDragDropHelper.HandleEditorDragOver(e, BeutlDataFormats.FilterEffect);
    }

    private async void Tag_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FilterEffectEditorViewModel { IsDisposed: false } viewModel) return;

        object? result = await SelectTypeOrReference(viewModel, sender as Control);

        try
        {
            switch (result)
            {
                case Type type:
                    viewModel.AddItem(type);
                    break;
                case FilterEffect fe:
                    viewModel.AddTarget(fe);
                    break;
            }
        }
        catch (Exception ex)
        {
            Notifications.ShowError(Strings.Error, ex.Message);
        }
    }

    private Task<object?> SelectTypeOrReference(FilterEffectEditorViewModel viewModel, Control? button)
    {
        return PickerGuard.RunAsync(this, button, () => CoreObjectPickerHelper.ShowTypeOrReferenceAsync(
            this, viewModel, KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect), captureThumbnails: true,
            viewModel.GetAvailableTargets));
    }

    private async void ChangeFilterTypeClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FilterEffectEditorViewModel { IsDisposed: false } viewModel) return;

        object? result = await SelectTypeOrReference(viewModel, null);

        try
        {
            switch (result)
            {
                case Type type:
                    viewModel.ChangeType(type);
                    break;
                case FilterEffect target:
                    viewModel.ChangeType(typeof(FilterEffectPresenter));
                    viewModel.SetTarget(target);
                    break;
            }
        }
        catch (Exception ex)
        {
            Notifications.ShowError(Strings.Error, ex.Message);
        }
    }

    private void SetNullClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FilterEffectEditorViewModel { IsDisposed: false } viewModel) return;

        viewModel.SetNull();
    }

    private void SelectEffectClick(object? sender, RoutedEventArgs e)
    {
        (DataContext as FilterEffectEditorViewModel)?.SelectEffect();
    }

    private async void SelectTarget_Requested(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FilterEffectEditorViewModel { IsDisposed: false } vm) return;

        await TargetSelectionHelper.PickTargetAsync(this, sender as Control, vm);
    }
}

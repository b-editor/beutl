using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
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
    private readonly LazyPresenterEditorParts _parts;

    public FilterEffectEditor()
    {
        InitializeComponent();
        _parts = new LazyPresenterEditorParts(
            expandToggle,
            content,
            () => DataContext is not FilterEffectEditorViewModel { IsPresenter.Value: true },
            BuildContent,
            BuildReferenceEditor);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);

        FallbackObjectViewHelper.Attach(this, view => content.Children.Add(view));

        EditorMenuHelper.AttachRepairMenus(
            this,
            (FAMenuFlyout)expandToggle.ContextFlyout!,
            () => DataContext is FilterEffectEditorViewModel { NeedsRepair: true });
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _parts.Follow((DataContext as FilterEffectEditorViewModel)?.IsPresenter);
    }

    private void BuildContent()
    {
        content.Children.Insert(0, new EffectEditorContent());
    }

    private void BuildReferenceEditor()
    {
        if (((IDataTemplate)Resources["ReferenceEditorTemplate"]!).Build(null) is Panel panel)
        {
            if (panel.Children.OfType<ReferenceEditor>().FirstOrDefault()?.MenuContent is Button { Flyout: FAMenuFlyout refFlyout })
            {
                EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, refFlyout);
            }
            rootGrid.Children.Insert(1, panel);
        }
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
                case SingleTypeLibraryItem item:
                    viewModel.AddItem(item.ImplementationType, item.Id);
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
                case SingleTypeLibraryItem item:
                    viewModel.ChangeType(item.ImplementationType, item.Id);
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

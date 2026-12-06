using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ObjectPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Engine;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class CoreObjectEditor : UserControl
{
    public static readonly FuncValueConverter<bool, string> ReplaceObjectLabelConverter =
        new(isSealed => isSealed ? Strings.ReplaceObject : Strings.ReplaceObjectMenu);

    private bool _referenceCreated;
    private bool _contentCreated;
    private IDisposable? _presenterSubscription;

    public CoreObjectEditor()
    {
        InitializeComponent();
        expandToggle.GetObservable(ToggleButton.IsCheckedProperty)
            .Where(v => v == true)
            .Subscribe(_ => EnsureContent());
        ExpandTransitionHelper.Attach(expandToggle, content, canShow: () => DataContext is not ICoreObjectEditorViewModel { IsPresenter.Value: true });
        FallbackObjectViewHelper.Attach(this, view => content.Children.Add(view));

        EditorMenuHelper.AttachCopyPasteAndTemplateMenus(
            this,
            (FAMenuFlyout)expandToggle.ContextFlyout!);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _presenterSubscription?.Dispose();
        _presenterSubscription = null;
        if (DataContext is ICoreObjectEditorViewModel vm)
        {
            _presenterSubscription = vm.IsPresenter.Subscribe(isPresenter =>
            {
                if (isPresenter)
                {
                    EnsureReferenceEditor();
                    UiMotion.Cancel(content);
                    content.Opacity = 1;
                    content.IsVisible = false;
                }
                else if (expandToggle.IsChecked == true)
                {
                    EnsureContent();
                    UiMotion.Cancel(content);
                    content.Opacity = 1;
                    content.IsVisible = true;
                }
            });
        }
    }

    private void EnsureContent()
    {
        if (_contentCreated) return;
        _contentCreated = true;
        if (((IDataTemplate)Resources["ContentTemplate"]!).Build(null) is Control built)
        {
            content.Children.Insert(0, built);
        }
    }

    private void EnsureReferenceEditor()
    {
        if (_referenceCreated) return;
        _referenceCreated = true;
        if (((IDataTemplate)Resources["ReferenceEditorTemplate"]!).Build(null) is ReferenceEditor reference)
        {
            if (reference.MenuContent is Button { Flyout: FAMenuFlyout refFlyout })
            {
                EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, refFlyout);
            }
            rootGrid.Children.Insert(1, reference);
        }
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not IObjectEditorCommands { IsDisposed: false } viewModel) return;

        if (EditorDragDropHelper.TryApplyDroppedTemplate(e, viewModel))
        {
            e.Handled = true;
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        EditorDragDropHelper.HandleTemplateFileDragOver(e);
    }

    private void Navigate_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ICoreObjectEditorViewModel { IsDisposed: false } viewModel) return;
        if (viewModel.GetService<IEditorContext>() is not { } editorContext) return;

        ObjectPropertyTabViewModel.Open(editorContext, viewModel.Value.Value, viewModel);
    }

    private async void NewClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ICoreObjectEditorViewModel { IsDisposed: false } viewModel) return;

        await CoreObjectPickerHelper.NewInstanceOrPickAsync(this, sender as Button, viewModel);
    }

    private void SetNullClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ICoreObjectEditorViewModel { IsDisposed: false } viewModel) return;

        viewModel.SetNull();
    }

    private async void SelectTarget_Requested(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ICoreObjectEditorViewModel { IsDisposed: false } viewModel) return;

        await TargetSelectionHelper.PickTargetAsync(this, sender as Control, viewModel);
    }
}

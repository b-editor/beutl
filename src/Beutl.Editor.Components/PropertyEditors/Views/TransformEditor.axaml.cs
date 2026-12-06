using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics.Transformation;
using Beutl.Models;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class TransformEditor : UserControl
{
    private FAMenuFlyout? _addFlyout;
    private bool _referenceCreated;
    private bool _contentCreated;
    private IDisposable? _presenterSubscription;

    public TransformEditor()
    {
        InitializeComponent();
        expandToggle.GetObservable(ToggleButton.IsCheckedProperty)
            .Where(v => v == true)
            .Subscribe(_ => EnsureContent());
        ExpandTransitionHelper.Attach(expandToggle, content, canShow: () => DataContext is not TransformEditorViewModel { IsPresenter.Value: true });

        var expandFlyout = (FAMenuFlyout)expandToggle.ContextFlyout!;
        AttachLazyTransformTypes(expandFlyout, ChangeTypeMenu);

        FallbackObjectViewHelper.Attach(this, view => content.Children.Add(view));

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);

        EditorMenuHelper.AttachRepairMenus(
            this,
            expandFlyout,
            () => DataContext is TransformEditorViewModel { NeedsRepair: true });
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _presenterSubscription?.Dispose();
        _presenterSubscription = null;
        if (DataContext is TransformEditorViewModel vm)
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
        content.Children.Insert(0, new EffectEditorContent());
    }

    private void EnsureReferenceEditor()
    {
        if (_referenceCreated) return;
        _referenceCreated = true;
        if (((IDataTemplate)Resources["ReferenceEditorTemplate"]!).Build(null) is ReferenceEditor reference)
        {
            if (reference.MenuContent is Button { Flyout: FAMenuFlyout refFlyout })
            {
                if (refFlyout.Items.OfType<FAMenuFlyoutSubItem>().FirstOrDefault() is { } subMenu)
                    AttachLazyTransformTypes(refFlyout, subMenu);
                EditorMenuHelper.AttachCopyPasteAndTemplateMenus(this, refFlyout);
            }
            rootGrid.Children.Insert(1, reference);
        }
    }

    private void AttachLazyTransformTypes(FAMenuFlyout flyout, FAMenuFlyoutSubItem subMenu)
    {
        bool populated = false;
        flyout.Opening += (_, _) =>
        {
            if (populated) return;
            populated = true;
            subMenu.ItemsSource = CreateMenuItems(TransformTypeClicked);
        };
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not TransformEditorViewModel { IsDisposed: false } viewModel) return;

        if (EditorDragDropHelper.TryHandleEditorDrop<Transform>(
                viewModel.GetRequiredService<ObjectTemplateService>(), e,
                BeutlDataFormats.Transform,
                tryPasteJson: viewModel.TryPasteJson,
                onTemplateInstance: instance => viewModel.AddItem(instance),
                onTypePayload: type =>
                {
                    KnownTransformType knownType = TransformEditorViewModel.FromDroppedType(type);
                    if (knownType == KnownTransformType.Unknown)
                        return false;

                    viewModel.AddItem(knownType);
                    return true;
                }))
        {
            e.Handled = true;
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        EditorDragDropHelper.HandleEditorDragOver(e, BeutlDataFormats.Transform);
    }

    private static FAMenuFlyoutItem[] CreateMenuItems(EventHandler<RoutedEventArgs> handler)
    {
        return TransformEditorViewModel.KnownTransforms.Select(x =>
            {
                var obj = new FAMenuFlyoutItem() { Tag = x.Kind, Text = x.Name() };
                obj.Click += handler;

                if (x.IconKey != null)
                {
                    obj.IconSource = new FAPathIconSource
                    {
                        Data = Application.Current?.FindResource(x.IconKey) as Avalonia.Media.Geometry
                    };
                }

                return obj;
            })
            .ToArray();
    }

    private void Tag_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TransformEditorViewModel { IsDisposed: false })
        {
            _addFlyout ??= new FAMenuFlyout
            {
                Placement = PlacementMode.Pointer,
                ItemsSource = CreateMenuItems(AddTransformClick)
            };
            _addFlyout.ShowAt(expandToggle);
        }
    }

    private void AddTransformClick(object? sender, RoutedEventArgs e)
    {
        if (sender is FAMenuFlyoutItem { Tag: KnownTransformType type }
            && DataContext is TransformEditorViewModel { IsDisposed: false } viewModel)
        {
            viewModel.AddItem(type);
        }
    }

    private void TransformTypeClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is FAMenuFlyoutItem { Tag: KnownTransformType type }
            && DataContext is TransformEditorViewModel { IsDisposed: false } viewModel)
        {
            viewModel.ChangeType(type);
        }
    }

    private void SetNullClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is TransformEditorViewModel { IsDisposed: false } viewModel)
        {
            viewModel.SetNull();
        }
    }

    private async void SelectTarget_Requested(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TransformEditorViewModel { IsDisposed: false } vm) return;

        await TargetSelectionHelper.PickTargetAsync(this, sender as Control, vm);
    }
}

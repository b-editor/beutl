using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics.Transformation;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public partial class TransformEditor : UserControl
{
    private FAMenuFlyout? _addFlyout;
    private readonly LazyPresenterEditorParts _parts;

    public TransformEditor()
    {
        InitializeComponent();
        _parts = new LazyPresenterEditorParts(
            expandToggle,
            content,
            () => DataContext is not TransformEditorViewModel { IsPresenter.Value: true },
            BuildContent,
            BuildReferenceEditor
        );

        var expandFlyout = (FAMenuFlyout)expandToggle.ContextFlyout!;
        AttachLazyTransformTypes(expandFlyout, ChangeTypeMenu);

        FallbackObjectViewHelper.Attach(this, view => content.Children.Add(view));

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);

        EditorMenuHelper.AttachRepairMenus(this, expandFlyout, () =>
            DataContext is TransformEditorViewModel { NeedsRepair: true }
        );
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _parts.Follow((DataContext as TransformEditorViewModel)?.IsPresenter);
    }

    private void BuildContent()
    {
        content.Children.Insert(0, new EffectEditorContent());
    }

    private void BuildReferenceEditor()
    {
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

    private void AttachLazyTransformTypes(FAMenuFlyout flyout, FAMenuFlyoutSubItem subMenu) =>
        LazyPresenterEditorParts.PopulateOnFirstOpening(flyout, () =>
            subMenu.ItemsSource = CreateMenuItems(type => ViewModel?.ChangeType(type))
        );

    private void Drop(object? sender, DragEventArgs e)
    {
        if (DataContext is not TransformEditorViewModel { IsDisposed: false } viewModel)
            return;

        if (
            EditorDragDropHelper.TryHandleEditorDrop<Transform>(
                viewModel.GetRequiredService<ObjectTemplateService>(),
                e,
                BeutlDataFormats.Transform,
                tryPasteJson: viewModel.TryPasteJson,
                onTemplateInstance: instance => viewModel.AddItem(instance),
                onTypePayload: (type, libraryItemId) =>
                {
                    LibraryService? library = viewModel.GetService<LibraryService>();
                    SingleTypeLibraryItem? configuredItem = !string.IsNullOrWhiteSpace(libraryItemId)
                        ? library?.FindItem(libraryItemId) as SingleTypeLibraryItem
                        : null;
                    bool configured =
                        configuredItem is { IsConfigured: true }
                        && type.IsAssignableFrom(configuredItem.ImplementationType);
                    if (!configured && TransformEditorViewModel.FromDroppedType(type) == KnownTransformType.Unknown)
                        return false;

                    if (
                        LibraryItemFactory.CreateInstance(configured ? configuredItem : null, type)
                        is not Transform instance
                    )
                        return false;

                    viewModel.AddItem(instance);
                    return true;
                }
            )
        )
        {
            e.Handled = true;
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        EditorDragDropHelper.HandleEditorDragOver(e, BeutlDataFormats.Transform);
    }

    private TransformEditorViewModel? ViewModel =>
        DataContext is TransformEditorViewModel { IsDisposed: false } viewModel ? viewModel : null;

    internal static FAMenuFlyoutItem[] CreateMenuItems(Action<KnownTransformType> chosen)
    {
        return TransformEditorViewModel
            .KnownTransforms.Select(x =>
            {
                var obj = new FAMenuFlyoutItem() { Tag = x.Kind, Text = x.Name() };
                obj.Click += (_, _) => chosen(x.Kind);

                if (x.IconKey != null)
                {
                    obj.IconSource = new FAPathIconSource
                    {
                        Data = Application.Current?.FindResource(x.IconKey) as Avalonia.Media.Geometry,
                    };
                }

                return obj;
            })
            .ToArray();
    }

    private void Tag_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            _addFlyout ??= new FAMenuFlyout
            {
                Placement = PlacementMode.Pointer,
                ItemsSource = CreateMenuItems(type => ViewModel?.AddItem(type)),
            };
            _addFlyout.ShowAt(expandToggle);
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
        if (DataContext is not TransformEditorViewModel { IsDisposed: false } vm)
            return;

        await TargetSelectionHelper.PickTargetAsync(this, sender as Control, vm);
    }
}

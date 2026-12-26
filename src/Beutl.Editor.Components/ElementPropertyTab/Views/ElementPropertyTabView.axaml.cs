using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

public sealed partial class ElementPropertyTabView : UserControl
{
    private readonly PropertyLinkSelectionAttachment _linkSelection;
    private IDisposable? _revealSubscription;

    public ElementPropertyTabView()
    {
        InitializeComponent();
        _linkSelection = new PropertyLinkSelectionAttachment(this, linkSelectionPrompt);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _linkSelection.SetDataContext(DataContext);
        _revealSubscription?.Dispose();
        // Selecting a new element rebuilds the items and expanding one relays out its editors, so
        // look for the containers once that layout pass has run.
        _revealSubscription = (DataContext as ElementPropertyTabViewModel)?.RevealRequested.Subscribe(request =>
            Dispatcher.UIThread.Post(() => Reveal(request.Item, request.Property), DispatcherPriority.Background)
        );
    }

    private ElementPropertyTabViewModel? ViewModel => DataContext as ElementPropertyTabViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ungroupGesture.Text = GetCommandGestureExtension
            .GetKeyGesture(typeof(TimelineTabExtension), "timeline.ungroup")
            ?.ToString("p", null);
    }

    private void UngroupClick(object? sender, RoutedEventArgs e) => ViewModel?.GroupContent.Value?.Ungroup();

    private void UnlockClick(object? sender, RoutedEventArgs e) => ViewModel?.Head.Value?.ToggleLocked();

    private void BackClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel)
            return;

        viewModel.ShowsAllProperties.Value = false;
        viewModel.SearchInput.Value = "";
    }

    private void Reveal(EngineObjectPropertyViewModel item, IPropertyEditorContext? property, bool retry = true)
    {
        if (ViewModel?.ShowsAllProperties.Value == false)
        {
            RevealField(item, property, retry);
            return;
        }

        if (itemsControl.ContainerFromItem(item) is not { } container)
            return;

        Control target = container;
        if (property is not null)
        {
            Control? row = container
                .GetVisualDescendants()
                .OfType<EngineObjectPropertyView>()
                .FirstOrDefault()
                ?.propertiesList.ContainerFromItem(property);
            row ??= container
                .GetVisualDescendants()
                .OfType<PropertyEditorGroup>()
                .FirstOrDefault(group =>
                    group.DataContext is PropertyEditorGroupContext context && context.Properties.Contains(property)
                )
                ?.Reveal(property);
            if (row is not null)
            {
                target = row;
            }
            else if (retry)
            {
                Dispatcher.UIThread.Post(() => Reveal(item, property, retry: false), DispatcherPriority.Background);
                return;
            }
        }

        target.BringIntoView();
        EditFlash.Run(target);
    }

    private void RevealField(EngineObjectPropertyViewModel item, IPropertyEditorContext? property, bool retry)
    {
        if (fieldsControl.ContainerFromItem(item) is not { } container)
            return;

        Control target = container;
        if (property is not null)
        {
            if (
                container
                    .GetVisualDescendants()
                    .OfType<Control>()
                    .FirstOrDefault(control => ReferenceEquals(control.DataContext, property)) is
                { } field
            )
            {
                target = field;
            }
            else if (retry)
            {
                Dispatcher.UIThread.Post(
                    () => RevealField(item, property, retry: false),
                    DispatcherPriority.Background
                );
                return;
            }
        }

        target.BringIntoView();
        EditFlash.Run(target);
    }

    // While several elements are selected, the object goes into the copy that stands for them, and so into each. Into a
    // group it goes as an element of its own, but for what works on the content of the group.
    private async void Drop(object? sender, DragEventArgs e)
    {
        if (
            e.DataTransfer.TryGetValue(BeutlDataFormats.EngineObject) is { } typeName
            && TypeFormat.ToType(typeName) is { } item
            && DataContext is ElementPropertyTabViewModel { CanEdit.Value: true } vm
            && vm.DisplayedElement.Value is Element element
        )
        {
            string? libraryItemId = e.DataTransfer.TryGetValue(BeutlDataFormats.LibraryItemId);
            e.Handled = true;
            if (vm.GroupContent.Value is { } group && !item.IsAssignableTo(typeof(IFlowOperator)))
            {
                await group.AddAsync(item, libraryItemId);
                return;
            }

            vm.GetRequiredService<IElementObjectService>()
                .Add(
                    element,
                    (EngineObject)
                        LibraryItemFactory.CreateInstance(vm.GetService<LibraryService>(), libraryItemId, item)
                );
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        if (
            DataContext is ElementPropertyTabViewModel { CanEdit.Value: true }
            && e.DataTransfer.Contains(BeutlDataFormats.EngineObject)
        )
        {
            e.DragEffects = DragDropEffects.Copy | DragDropEffects.Link;
        }
    }
}

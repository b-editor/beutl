using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Xaml.Interactivity;
using Beutl.Controls;
using Beutl.Controls.Behaviors;
using Beutl.Controls.Converters;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

public sealed partial class EngineObjectPropertyView : UserControl
{
    private bool TryGetAgentTarget(
        [NotNullWhen(true)] out IEditorContext? editor,
        [NotNullWhen(true)] out EngineObject? obj
    )
    {
        if (
            DataContext is EngineObjectPropertyViewModel { Model: { } model } viewModel
            && model.FindHierarchicalParent<Scene>() is not null
            && viewModel.GetService<IEditorContext>() is { } context
        )
        {
            editor = context;
            obj = model;
            return true;
        }

        editor = null;
        obj = null;
        return false;
    }

    private void ObjectMenu_Opening(object? sender, EventArgs e)
    {
        sendToAgent.IsEnabled = TryGetAgentTarget(out var editor, out _) && AgentComposerLauncher.IsAvailable(editor);
    }

    private async void SendToAgent_Click(object? sender, RoutedEventArgs e)
    {
        if (TryGetAgentTarget(out var editor, out var obj))
            await AgentComposerLauncher.SendObjectAsync(editor, obj);
    }

    private IDisposable? _searchSubscription;

    public EngineObjectPropertyView()
    {
        InitializeComponent();
        propertiesList.ContainerPrepared += (_, e) =>
        {
            if (DataContext is EngineObjectPropertyViewModel viewModel)
                ShowRow(e.Container, viewModel.FindRows(viewModel.SearchText.Value));
        };
        Interaction.SetBehaviors(this, [new _DragBehavior() { DragControl = dragBorder }]);
        AddHandler(DragDrop.DragOverEvent, DragOver);
        AddHandler(DragDrop.DropEvent, Drop);
    }

    private void SaveAsTemplate_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not EngineObjectPropertyViewModel viewModel)
            return;

        string defaultName = TypeDisplayHelpers.GetLocalizedName(viewModel.Model.GetType());
        var templates = viewModel.GetRequiredService<ObjectTemplateService>();
        TemplateSaving.ShowSaveFlyout(
            viewModel.GetRequiredService<INotificationService>(),
            templates,
            viewModel.GetService<Media.FontManager>(),
            this,
            viewModel.Model,
            templates.GetUniqueName(defaultName),
            showAtPointer: false
        );
    }

    public void Remove_Click(object? sender, RoutedEventArgs e)
    {
        // Recovery protection still allows removing an object that holds what could not be loaded.
        if (DataContext is EngineObjectPropertyViewModel { CanReplace.Value: true } viewModel2)
        {
            EngineObject obj = viewModel2.Model;
            Element element = obj.FindRequiredHierarchicalParent<Element>();
            viewModel2.GetRequiredService<IElementObjectService>().Remove(element, obj);
        }
    }

    private void Drop(object? sender, DragEventArgs e)
    {
        if (
            e.DataTransfer.TryGetValue(BeutlDataFormats.EngineObject) is { } typeName
            && TypeFormat.ToType(typeName) is { } item2
            && DataContext is EngineObjectPropertyViewModel { CanEdit.Value: true } viewModel2
        )
        {
            string? libraryItemId = e.DataTransfer.TryGetValue(BeutlDataFormats.LibraryItemId);
            EngineObject obj = viewModel2.Model;
            Element element = obj.FindRequiredHierarchicalParent<Element>();
            Rect bounds = Bounds;
            Point position = e.GetPosition(this);
            double half = bounds.Height / 2;
            int index = element.Objects.IndexOf(obj);

            int insertIndex = half < position.Y ? index + 1 : index;
            viewModel2
                .GetRequiredService<IElementObjectService>()
                .InsertAt(
                    element,
                    insertIndex,
                    (EngineObject)
                        LibraryItemFactory.CreateInstance(viewModel2.GetService<LibraryService>(), libraryItemId, item2)
                );

            e.Handled = true;
        }
    }

    private void DragOver(object? sender, DragEventArgs e)
    {
        if (
            DataContext is EngineObjectPropertyViewModel { CanEdit.Value: true }
            && e.DataTransfer.Contains(BeutlDataFormats.EngineObject)
        )
        {
            e.DragEffects = DragDropEffects.Copy | DragDropEffects.Link;
        }
    }

    // Leaves the rows whose name is searched for, and nothing of an object without one.
    private void Search(EngineObjectPropertyViewModel viewModel, string text)
    {
        IReadOnlyCollection<IPropertyEditorContext?> rows = viewModel.FindRows(text);
        if (rows.Count > 0 && text.Length > 0)
            viewModel.IsExpanded.Value = true;
        ((Control)Content!).IsVisible = rows.Count > 0 || text.Length == 0;
        foreach (Control row in propertiesList.GetRealizedContainers())
            ShowRow(row, rows);
    }

    private void ShowRow(Control row, IReadOnlyCollection<IPropertyEditorContext?> rows) =>
        row.IsVisible = rows.Contains(propertiesList.ItemFromContainer(row) as IPropertyEditorContext);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _searchSubscription?.Dispose();
        _searchSubscription = null;
        if (DataContext is EngineObjectPropertyViewModel viewModel)
        {
            _searchSubscription = viewModel.SearchText.Subscribe(text => Search(viewModel, text));
            if (!viewModel.IsFallback.Value)
            {
                EngineObject obj = viewModel.Model;
                Type type = obj.GetType();
                headerText.Text = viewModel.TypeNames ?? TypeDisplayHelpers.GetLocalizedName(type);
                ToolTip.SetTip(headerPanel, TypeDisplayHelpers.GetLocalizedDescription(type));

                if (panel.Children.Count == 2)
                {
                    panel.Children.RemoveAt(0);
                }
            }
            else
            {
                headerText.Text = Strings.Unknown;

                if (panel.Children.Count == 1)
                {
                    panel.Children.Insert(0, new FallbackObjectView());
                }
            }
        }
    }

    private sealed class _DragBehavior : GenericDragBehavior
    {
        protected override void OnMoveDraggedItem(ItemsControl? itemsControl, int oldIndex, int newIndex)
        {
            if (
                itemsControl?.DataContext is ElementPropertyTabViewModel
                {
                    CanEdit.Value: true,
                    DisplayedElement.Value: { } element
                } viewModel
            )
            {
                viewModel.GetRequiredService<IElementObjectService>().Move(element, oldIndex, newIndex);
            }
        }
    }
}
